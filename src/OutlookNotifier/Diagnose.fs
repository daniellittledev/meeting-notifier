namespace OutlookNotifier

open System
open System.Text
open OutlookNotifier.Domain

/// The `--diagnose` report: a plain-text account of which folders were
/// scanned and how every email in the window fared against every rule, so a
/// rule that never fires can be debugged against real mail. Pure formatting.
module Diagnose =

    /// Folder display names with their ancestors, e.g. "Inbox/GitHub".
    let folderPaths (folders: MailFolder list) : Map<string, string> =
        let byId = folders |> List.map (fun f -> f.FolderId, f) |> Map.ofList
        let rec path (f: MailFolder) (depth: int) =
            match Map.tryFind f.ParentFolderId byId with
            | Some parent when depth < 32 -> path parent (depth + 1) + "/" + f.DisplayName
            | _ -> f.DisplayName
        folders |> List.map (fun f -> f.FolderId, path f 0) |> Map.ofList

    let private ruleLine (rule: Config.EmailRule) (email: Email) =
        let state = if EmailRules.isEnabled rule then "" else " [disabled]"
        let verdict = if EmailRules.matches rule email then "MATCH" else "no match"
        let checks =
            EmailRules.explain rule email
            |> List.map (fun c ->
                sprintf "%s %s %s" (if c.Passed then "+" else "-") c.Criterion (String.Join(" | ", c.Terms)))
            |> String.concat "; "
        sprintf "    %-8s %s%s: %s" verdict (EmailRules.label rule) state checks

    /// `rulesSource` says where `rules` came from, so a report run against
    /// a trial rules file can't be mistaken for one of the live rules.
    let report
        (rulesSource: string)
        (rules: Config.EmailRule list)
        (includedNames: string list)
        (since: DateTimeOffset)
        (diagnosis: MailDiagnosis)
        : string
        =
        let sb = StringBuilder()
        let line (s: string) = sb.AppendLine s |> ignore
        let paths = folderPaths diagnosis.Folders
        let included = EmailRules.includedFolderIds diagnosis.Folders includedNames
        line (sprintf "Mail received since %s (local time)" (since.LocalDateTime.ToString "yyyy-MM-dd HH:mm"))
        line (sprintf "Rules: %s" rulesSource)
        line ""
        line (sprintf "Configured folders: %s" (if List.isEmpty includedNames then "(none, Inbox only)" else String.Join(", ", includedNames)))
        for (name, resolution) in EmailRules.resolveIncludedFolders diagnosis.Folders includedNames do
            match resolution with
            | EmailRules.AlwaysScanned -> line (sprintf "  \"%s\" -> Inbox (always scanned)" name)
            | EmailRules.NotFound -> line (sprintf "  \"%s\" -> NOT FOUND among %d folders" name (List.length diagnosis.Folders))
            | EmailRules.Found fs -> for f in fs do line (sprintf "  \"%s\" -> %s" name (Map.find f.FolderId paths))
        line ""
        line "All folders:"
        let scanMark (f: MailFolder) =
            if EmailRules.isInbox f then "  <- always scanned"
            elif Set.contains f.FolderId included then "  <- scanned"
            else ""
        for f in diagnosis.Folders |> List.sortBy (fun f -> Map.find f.FolderId paths) do
            line (sprintf "  %s%s" (Map.find f.FolderId paths) (scanMark f))
        for (folderId, result) in diagnosis.ScannedFolders do
            let name =
                if folderId = EmailRules.inboxFolderId then "Inbox"
                else Map.tryFind folderId paths |> Option.defaultValue folderId
            line ""
            match result with
            | Error msg -> line (sprintf "== %s: FETCH FAILED: %s" name msg)
            | Ok(emails, truncated) ->
                let matched = emails |> List.filter (fun e -> EmailRules.firstMatch (EmailRules.enabledRules rules) e |> Option.isSome)
                line (sprintf "== %s: %d emails%s, %d match an enabled rule"
                        name (List.length emails) (if truncated then " (truncated)" else "") (List.length matched))
                for e in emails |> List.sortByDescending (fun e -> e.Received) do
                    line ""
                    line (sprintf "  %s  %s <%s>" (e.Received.LocalDateTime.ToString "ddd HH:mm") e.FromName e.FromAddress)
                    line (sprintf "    Subject: %s" e.Subject)
                    line (sprintf "    To/Cc:   %s" (String.Join(", ", e.Recipients)))
                    line (sprintf "    Preview: %s" (e.Preview.ReplaceLineEndings(" ")))
                    for r in rules do line (ruleLine r e)
        sb.ToString()
