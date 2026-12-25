/// Subtitle model plus SRT / WebVTT reading and writing.
module Subdrift.Core.Subtitle

open System
open System.IO
open System.Text
open System.Text.RegularExpressions

/// A single subtitle cue. Times are in seconds.
type Cue =
    { Index: int
      Start: float
      End: float
      /// What follows the times on the timing line: WebVTT cue settings such as
      /// `align:start line:0`, or the rare SRT `X1:… Y2:…` coordinates.
      Settings: string
      Text: string }

    member c.Duration = c.End - c.Start

type Format =
    | Srt
    | Vtt

type Document =
    { Cues: Cue list
      Format: Format
      /// WebVTT STYLE and REGION blocks, kept as they are.
      Preamble: string list
      /// Name of the text encoding the file was decoded with (for diagnostics).
      Encoding: string }

exception SubtitleParseError of string

let private timeRegex =
    Regex(
        @"^\s*(?<s>(?:\d+:)?\d{1,2}:\d{2}[\.,]\d{1,3})\s*-->\s*(?<e>(?:\d+:)?\d{1,2}:\d{2}[\.,]\d{1,3})(?<rest>.*)$",
        RegexOptions.Compiled
    )

/// Parses `hh:mm:ss,mmm`, `hh:mm:ss.mmm` or `mm:ss.mmm` into seconds.
let parseTimestamp (s: string) : float =
    let s = s.Trim().Replace(',', '.')
    let parts = s.Split(':')

    let h, m, sec =
        match parts with
        | [| h; m; sec |] -> float (int h), float (int m), sec
        | [| m; sec |] -> 0.0, float (int m), sec
        | _ -> raise (SubtitleParseError $"bad timestamp '{s}'")

    let secParts = sec.Split('.')
    let whole = float (int secParts[0])

    let frac =
        if secParts.Length > 1 then
            // "5" -> 0.5, "05" -> 0.05, "005" -> 0.005
            float (int secParts[1]) / Math.Pow(10.0, float secParts[1].Length)
        else
            0.0

    h * 3600.0 + m * 60.0 + whole + frac

/// Formats seconds as `hh:mm:ss<sep>mmm`. Negative values clamp to zero.
let formatTimestamp (sep: char) (seconds: float) : string =
    let totalMs = int64 (Math.Round(Math.Max(0.0, seconds) * 1000.0))
    let ms = totalMs % 1000L
    let totalS = totalMs / 1000L
    let s = totalS % 60L
    let m = (totalS / 60L) % 60L
    let h = totalS / 3600L
    sprintf "%02d:%02d:%02d%c%03d" h m s sep ms

let private splitBlocks (text: string) =
    let normalized = text.Replace("\r\n", "\n").Replace('\r', '\n')
    Regex.Split(normalized, @"\n\s*\n") |> Array.filter (fun b -> b.Trim().Length > 0)

/// Finds cues by their timing lines, not by blank lines: files in the wild miss
/// the blank line between two cues or have one inside a cue's text.
let private parseCues (text: string) : Cue list =
    let lines =
        text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
        |> Array.map (fun l -> l.TrimEnd())

    let blank i = i < 0 || lines[i].Trim().Length = 0
    let isNumber (l: string) = l.Trim().Length > 0 && l.Trim() |> Seq.forall Char.IsAsciiDigit

    let timings =
        [| for i in 0 .. lines.Length - 1 do
               if lines[i].Contains("-->") then
                   let m = timeRegex.Match(lines[i])

                   if m.Success then
                       i, m
                   elif blank (i - 1) || isNumber lines[i - 1] then
                       // Where a cue should start; elsewhere "-->" is ordinary text.
                       raise (SubtitleParseError $"bad timing line '{lines[i]}'") |]

    timings
    |> Array.mapi (fun n (ti, m) ->
        let stop =
            if n + 1 = timings.Length then
                lines.Length
            else
                // The line above the next timing line is that cue's id, if it has one.
                let next = fst timings[n + 1]
                let hasId = next - 1 > ti && (isNumber lines[next - 1] || (not (blank (next - 1)) && blank (next - 2)))
                if hasId then next - 1 else next

        let time (group: string) =
            try
                parseTimestamp m.Groups[group].Value
            with :? OverflowException ->
                raise (SubtitleParseError $"bad timing line '{lines[ti]}'")

        { Index = n + 1
          Start = time "s"
          End = time "e"
          Settings = m.Groups["rest"].Value.Trim()
          Text = lines[ti + 1 .. stop - 1] |> Array.filter (fun l -> l.Trim().Length > 0) |> String.concat "\n" })
    |> List.ofArray

/// Parses SRT text.
let parseSrt (text: string) : Cue list = parseCues text

let private startsWithWord (word: string) (block: string) =
    let t = block.TrimStart()
    t.StartsWith word && (t.Length = word.Length || Char.IsWhiteSpace t[word.Length])

/// STYLE and REGION blocks of a WebVTT file: cue settings refer to them.
let vttPreamble (text: string) : string list =
    splitBlocks text
    |> Array.filter (fun b -> startsWithWord "STYLE" b || startsWithWord "REGION" b)
    |> Array.map (fun b -> b.Trim())
    |> List.ofArray

/// Parses WebVTT text. NOTE / STYLE / REGION blocks are not cues.
let parseVtt (text: string) : Cue list =
    let blocks = splitBlocks text

    if blocks.Length = 0 || not (blocks[0].TrimStart('﻿').StartsWith("WEBVTT")) then
        raise (SubtitleParseError "missing WEBVTT header")

    blocks
    |> Seq.skip 1
    |> Seq.filter (fun b ->
        not (startsWithWord "NOTE" b || startsWithWord "STYLE" b || startsWithWord "REGION" b))
    |> Seq.collect parseCues
    |> Seq.mapi (fun i c -> { c with Index = i + 1 })
    |> List.ofSeq

let formatOfPath (path: string) =
    match Path.GetExtension(path).ToLowerInvariant() with
    | ".vtt" -> Vtt
    | _ -> Srt

let isSubtitlePath (path: string) =
    match Path.GetExtension(path).ToLowerInvariant() with
    | ".srt"
    | ".vtt" -> true
    | _ -> false

let private strictUtf8 = UTF8Encoding(false, true)

/// Decodes subtitle bytes: honours a BOM, tries strict UTF-8, then falls back to
/// a legacy code page (most old subtitles are windows-125x).
let decode (fallbackEncoding: string) (bytes: byte[]) : string * string =
    let hasPrefix (p: byte[]) =
        bytes.Length >= p.Length && Array.forall2 (=) p bytes[.. p.Length - 1]

    if hasPrefix [| 0xEFuy; 0xBBuy; 0xBFuy |] then
        Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), "utf-8"
    elif hasPrefix [| 0xFFuy; 0xFEuy |] then
        Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "utf-16le"
    elif hasPrefix [| 0xFEuy; 0xFFuy |] then
        Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), "utf-16be"
    else
        try
            strictUtf8.GetString bytes, "utf-8"
        with :? DecoderFallbackException ->
            Encoding.RegisterProvider CodePagesEncodingProvider.Instance

            let enc =
                try
                    Encoding.GetEncoding fallbackEncoding
                with :? ArgumentException ->
                    raise (SubtitleParseError $"unknown encoding '{fallbackEncoding}'")

            enc.GetString bytes, enc.WebName

let parse (format: Format) (text: string) =
    match format with
    | Srt -> parseSrt text
    | Vtt -> parseVtt text

/// Loads a subtitle file, detecting the encoding and the format (by extension).
let load (fallbackEncoding: string) (path: string) : Document =
    let text, enc = File.ReadAllBytes path |> decode fallbackEncoding
    let format = formatOfPath path
    let cues = parse format text

    if cues.IsEmpty then
        raise (SubtitleParseError $"no cues found in '{path}'")

    { Cues = cues
      Format = format
      Preamble = (if format = Vtt then vttPreamble text else [])
      Encoding = enc }

let render (format: Format) (cues: Cue list) : string =
    let sb = StringBuilder()

    // SRT coordinates mean nothing in WebVTT and the other way round.
    let settings (c: Cue) =
        let isSrt = c.Settings.StartsWith("X1:", StringComparison.OrdinalIgnoreCase)
        if c.Settings <> "" && isSrt = (format = Srt) then " " + c.Settings else ""

    match format with
    | Srt ->
        cues
        |> List.iteri (fun i c ->
            sb
                .Append(i + 1)
                .Append('\n')
                .Append(formatTimestamp ',' c.Start)
                .Append(" --> ")
                .Append(formatTimestamp ',' c.End)
                .Append(settings c)
                .Append('\n')
                .Append(c.Text)
                .Append("\n\n")
            |> ignore)
    | Vtt ->
        sb.Append("WEBVTT\n\n") |> ignore

        cues
        |> List.iter (fun c ->
            sb
                .Append(formatTimestamp '.' c.Start)
                .Append(" --> ")
                .Append(formatTimestamp '.' c.End)
                .Append(settings c)
                .Append('\n')
                .Append(c.Text)
                .Append("\n\n")
            |> ignore)

    sb.ToString()

/// Writes cues as UTF-8 (no BOM) in the format implied by the path's extension.
let save (path: string) (cues: Cue list) =
    File.WriteAllText(path, render (formatOfPath path) cues, UTF8Encoding(false))

/// Like `save`, and carries over the styles of the document the cues came from.
let saveFrom (source: Document) (path: string) (cues: Cue list) =
    match formatOfPath path, source.Preamble with
    | Vtt, (_ :: _ as blocks) ->
        let header = "WEBVTT\n\n"
        let styles = blocks |> List.map (fun b -> b + "\n\n") |> String.concat ""
        File.WriteAllText(path, header + styles + (render Vtt cues).Substring header.Length, UTF8Encoding(false))
    | _ -> save path cues

/// Applies `t -> scale * t + offset` to every cue.
let transform (scale: float) (offset: float) (cues: Cue list) =
    cues
    |> List.map (fun c ->
        { c with
            Start = scale * c.Start + offset
            End = scale * c.End + offset })

/// Repairs what a piecewise shift can break: negative times and overlaps at
/// segment boundaries. Cues pushed entirely before zero are dropped.
/// Cues that already overlapped in `original` (two speakers, a sign plus a line)
/// are left alone.
let sanitize (original: Cue list) (shifted: Cue list) =
    let sorted =
        List.zip original shifted
        |> List.filter (fun (_, c) -> c.End > 0.0)
        |> List.map (fun (o, c) -> o, { c with Start = max 0.0 c.Start })
        |> List.sortBy (fun (_, c) -> c.Start)
        |> Array.ofList

    let overlapped (a: Cue) (b: Cue) = a.End > b.Start && b.End > a.Start

    sorted
    |> Array.mapi (fun i (o, c) ->
        let mutable stop = c.End
        let mutable j = i + 1

        while j < sorted.Length && (snd sorted[j]).Start < stop do
            let nextOriginal, next = sorted[j]

            if not (overlapped o nextOriginal) then
                stop <- max (c.Start + 0.05) (next.Start - 0.001)
                j <- sorted.Length
            else
                j <- j + 1

        { c with Index = i + 1; End = stop })
    |> List.ofArray
