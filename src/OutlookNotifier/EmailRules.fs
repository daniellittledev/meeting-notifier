namespace OutlookNotifier

open System
open OutlookNotifier.Domain

/// Pure email-rule matching and "which emails are new this tick" logic. No
/// I/O, so the matching rules and the polling cursor can be unit-tested.
module EmailRules =

    let private hasText (s: string) = not (String.IsNullOrWhiteSpace s)

    let private containsCI (needle: string) (haystack: string) =
        hasText haystack
        && haystack.IndexOf(needle.Trim(), StringComparison.OrdinalIgnoreCase) >= 0

    /// Split a comma-separated criterion into its non-empty, trimmed terms.
    let private terms (s: string) : string list =
        if isNull s then []
        else
            s.Split(',')
            |> Array.map (fun t -> t.Trim())
            |> Array.filter hasText
            |> List.ofArray

    let private startsWithCI (prefix: string) (s: string) =
        hasText s
        && s.TrimStart().StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase)

    /// A rule needs at least one matching criterion, otherwise it would match
    /// every email in the mailbox. A subject exclusion doesn't count — on its
    /// own it would match nearly everything.
    let isActive (rule: Config.EmailRule) =
        not (List.isEmpty (terms rule.From))
        || not (List.isEmpty (terms rule.RecipientContains))
        || not (List.isEmpty (terms rule.SubjectContains))
        || not (List.isEmpty (terms rule.BodyContains))

    let activeRules (rules: Config.EmailRule seq) : Config.EmailRule list =
        rules |> Seq.filter isActive |> List.ofSeq

    let isEnabled (rule: Config.EmailRule) = not rule.Disabled

    /// The rules that raise reminders: complete and not switched off.
    let enabledRules (rules: Config.EmailRule seq) : Config.EmailRule list =
        rules |> Seq.filter (fun r -> isActive r && isEnabled r) |> List.ofSeq

    /// One set criterion of a rule and whether `email` passes it.
    type CriterionCheck =
        { Criterion: string
          Terms: string list
          Passed: bool }

    /// Each criterion `rule` sets, checked against `email`. A criterion is a
    /// comma-separated list of case-insensitive partial matches that passes
    /// when any one term hits; the subject exclusion passes when no prefix
    /// starts the subject. Unset criteria are left out.
    let explain (rule: Config.EmailRule) (email: Email) : CriterionCheck list =
        let check name criterion (passes: string list -> bool) =
            match terms criterion with
            | [] -> None
            | ts -> Some { Criterion = name; Terms = ts; Passed = passes ts }
        [ check "From" rule.From (List.exists (fun t ->
              containsCI t email.FromAddress || containsCI t email.FromName))
          check "To/Cc" rule.RecipientContains (List.exists (fun t ->
              email.Recipients |> List.exists (containsCI t)))
          check "Subject" rule.SubjectContains (List.exists (fun t -> containsCI t email.Subject))
          check "Body" rule.BodyContains (List.exists (fun t -> containsCI t email.Preview))
          check "Skip subject prefix" rule.SubjectExcludesPrefix (List.forall (fun p ->
              not (startsWithCI p email.Subject))) ]
        |> List.choose id

    /// Does `email` satisfy `rule`? Every criterion that's set must pass;
    /// a rule with no matching criterion matches nothing.
    let matches (rule: Config.EmailRule) (email: Email) : bool =
        isActive rule && explain rule email |> List.forall (fun c -> c.Passed)

    /// The label shown for a rule: its name, or a summary of its criteria.
    let label (rule: Config.EmailRule) : string =
        if hasText rule.Name then rule.Name.Trim()
        else
            [ (if hasText rule.From then Some(rule.From.Trim()) else None)
              (if hasText rule.RecipientContains then Some(sprintf "to/cc %s" (rule.RecipientContains.Trim())) else None)
              (if hasText rule.SubjectContains then Some(sprintf "\"%s\"" (rule.SubjectContains.Trim())) else None)
              (if hasText rule.BodyContains then Some(sprintf "body \"%s\"" (rule.BodyContains.Trim())) else None)
              (if hasText rule.SubjectExcludesPrefix then Some(sprintf "not %s" (rule.SubjectExcludesPrefix.Trim())) else None) ]
            |> List.choose id
            |> String.concat " · "

    let firstMatch (rules: Config.EmailRule list) (email: Email) : Config.EmailRule option =
        rules |> List.tryFind (fun r -> matches r email)

    /// Where a dry-run match stands in the live app. Only `Missed` is a real
    /// miss: the poller scanned past the email with rules that match it and
    /// never surfaced it.
    type SurfacedStatus =
        | Pending
        | CheckedOff
        /// Folded into its pull request's row rather than shown as its own.
        | Grouped
        | Missed
        /// Newer than the poller's cursor, so the next poll decides it.
        | NotYetPolled
        /// No rule the poller is running matches it: the tested rule is
        /// disabled, or was added or edited since startup.
        | RuleNotLive

    /// What the running poller is working with, so a dry run can tell a real
    /// miss from mail it simply hasn't evaluated with these rules.
    type LivePoller =
        { Rules: Config.EmailRule list
          Cursor: DateTimeOffset
          /// Pending, CheckedOff or Grouped for mail already handled, else None.
          Surfaced: EmailId -> SurfacedStatus option }

    type DryRunMatch =
        { Alert: EmailAlert
          Status: SurfacedStatus }

    /// What `rules` would have picked up from one fetch, without raising any
    /// reminders. `Truncated` means the fetch hit its page cap, so older mail
    /// in the window wasn't scanned.
    type DryRunReport =
        { Scanned: int
          Truncated: bool
          Matches: DryRunMatch list }

    let private statusIn (live: LivePoller) (email: Email) : SurfacedStatus =
        let liveRuleMatches = firstMatch live.Rules email |> Option.isSome
        match live.Surfaced email.Id with
        | Some status -> status
        | None when not liveRuleMatches -> RuleNotLive
        | None when email.Received >= live.Cursor -> NotYetPolled
        | None -> Missed

    /// Run `rules` over `batch` the same way polling does (first matching
    /// rule wins), newest first, tagging each match with where it stands in
    /// the `live` poller.
    let dryRun
        (live: LivePoller)
        (rules: Config.EmailRule list)
        (batch: MailBatch)
        : DryRunReport
        =
        let emails = batch.Emails |> List.distinctBy (fun e -> e.Id)
        let matches =
            emails
            |> List.sortByDescending (fun e -> e.Received)
            |> List.choose (fun e ->
                firstMatch rules e
                |> Option.map (fun r ->
                    { Alert = { Email = e; RuleName = label r; Activity = None }
                      Status = statusIn live e }))
        { Scanned = List.length emails
          Truncated = batch.Truncated
          Matches = matches }

    /// Graph's well-known id for the Inbox, which is always scanned.
    let inboxFolderId = "inbox"

    let isInbox (f: MailFolder) =
        String.Equals(f.DisplayName.Trim(), "Inbox", StringComparison.OrdinalIgnoreCase)

    /// What a configured folder name resolved to.
    type FolderResolution =
        /// "Inbox": scanned regardless, so naming it is a no-op.
        | AlwaysScanned
        | Found of MailFolder list
        | NotFound

    /// Resolve each configured name (case-insensitive, exact name, no
    /// sub-folders: a sub-folder is only scanned when named in its own
    /// right) against the mailbox's folders. Blank names are dropped.
    let resolveIncludedFolders
        (folders: MailFolder list)
        (includedNames: string list)
        : (string * FolderResolution) list
        =
        let named (n: string) (f: MailFolder) =
            String.Equals(f.DisplayName.Trim(), n, StringComparison.OrdinalIgnoreCase)
        includedNames
        |> List.map (fun n -> n.Trim())
        |> List.filter hasText
        |> List.map (fun n ->
            let hits = folders |> List.filter (named n)
            let resolution =
                if hits |> List.exists isInbox then AlwaysScanned
                elif List.isEmpty hits then NotFound
                else Found hits
            n, resolution)

    /// Folder ids to scan in addition to the Inbox.
    let includedFolderIds
        (folders: MailFolder list)
        (includedNames: string list)
        : Set<string>
        =
        resolveIncludedFolders folders includedNames
        |> List.collect (fun (_, r) ->
            match r with
            | Found fs -> fs |> List.map (fun f -> f.FolderId)
            | AlwaysScanned | NotFound -> [])
        |> Set.ofList

    /// Every folder a poll fetches, Inbox first. Shared by the poller and
    /// `--diagnose` so the diagnostic always mirrors what is polled.
    let scannedFolderIds (included: Set<string>) : string list =
        inboxFolderId :: Set.toList included

    /// Polling cursor. `Since` is the receivedDateTime lower bound for the
    /// next fetch; `Seen` holds every email already evaluated (with its
    /// received time, so it can be pruned once it falls behind `Since`).
    type EmailState =
        { Since: DateTimeOffset
          Seen: Map<EmailId, DateTimeOffset> }

    /// How far behind `now` the cursor trails, so mail that lands with a
    /// slightly earlier receivedDateTime (server delays, clock skew) is still
    /// picked up. Re-fetched mail is de-duplicated via `Seen`.
    let overlap = TimeSpan.FromMinutes 15.0

    /// A newly-seen email and the label of the first rule it matched. Mail
    /// that matches no rule is kept, as it may still update a listed pull
    /// request's row.
    type Incoming =
        { Email: Email
          RuleName: string option }

    /// Given one poll's batch (fetched from `state.Since`), return the
    /// newly-seen emails (oldest first) and the advanced state.
    /// A truncated batch only advances the cursor to the newest message it
    /// actually fetched, so the rest is picked up on the next poll instead
    /// of being skipped.
    let computeNew
        (now: DateTimeOffset)
        (rules: Config.EmailRule list)
        (batch: MailBatch)
        (state: EmailState)
        : Incoming list * EmailState
        =
        let fresh =
            batch.Emails
            |> List.distinctBy (fun e -> e.Id)
            |> List.filter (fun e -> not (Map.containsKey e.Id state.Seen))
        let incoming =
            fresh
            |> List.sortBy (fun e -> e.Received)
            |> List.map (fun e ->
                { Email = e
                  RuleName = firstMatch rules e |> Option.map label })
        let target =
            if batch.Truncated then
                batch.NewestReceived |> Option.defaultValue state.Since
            else now - overlap
        let since' = max state.Since target
        let seen' =
            fresh
            |> List.fold (fun acc e -> Map.add e.Id e.Received acc) state.Seen
            |> Map.filter (fun _ received -> received >= since')
        incoming, { Since = since'; Seen = seen' }
