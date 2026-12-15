namespace OutlookNotifier

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open OutlookNotifier.Domain

/// Email reminders persisted across restarts at
/// `%APPDATA%\OutlookNotifier\email-reminders.json`: the reminders still
/// waiting to be checked off, the ones already ticked off (so a re-fetch
/// never re-alerts them) and the polling cursor (so mail that arrives
/// while the app is closed is caught up on next launch).
///
/// Everything except `load`/`save` is pure.
module EmailStore =

    // DTOs first: F# infers a record literal from the last-declared type
    // with matching fields, so the domain record below must come after.
    [<CLIMutable>]
    type PendingDto =
        { Id: string
          Subject: string
          FromName: string
          FromAddress: string
          Received: DateTimeOffset
          WebLink: string
          RuleName: string }

    [<CLIMutable>]
    type CompletedDto = { Id: string; Received: DateTimeOffset }

    [<CLIMutable>]
    type StoreDto =
        { Since: Nullable<DateTimeOffset>
          Pending: PendingDto[]
          Completed: CompletedDto[] }

    type EmailStore =
        { /// The polling cursor as of the last successful poll.
          Since: DateTimeOffset option
          /// Reminders shown and not yet checked off, oldest first.
          Pending: EmailAlert list
          /// Checked-off emails, keyed by id, with their received time so
          /// they can be pruned once they're too old to be fetched again.
          Completed: Map<EmailId, DateTimeOffset> }

    let empty =
        { Since = None
          Pending = []
          Completed = Map.empty }

    /// Checked-off ids are kept at least this long. Catch-up can reach
    /// further back after a long absence, so `prune` also keeps anything a
    /// restart could still re-fetch.
    let completedRetention = TimeSpan.FromDays 30.0

    /// Has this email already been surfaced (pending or checked off)?
    let knows (id: EmailId) (store: EmailStore) : bool =
        Map.containsKey id store.Completed
        || store.Pending |> List.exists (fun a -> a.Email.Id = id)

    let surfacedStatus (store: EmailStore) (id: EmailId) : EmailRules.SurfacedStatus option =
        if Map.containsKey id store.Completed then Some EmailRules.CheckedOff
        elif store.Pending |> List.exists (fun a -> a.Email.Id = id) then Some EmailRules.Pending
        else None

    let addPending (alerts: EmailAlert list) (store: EmailStore) : EmailStore =
        let fresh = alerts |> List.filter (fun a -> not (knows a.Email.Id store))
        { store with Pending = store.Pending @ fresh }

    /// Check an email off: drop it from Pending and remember it as done.
    let private markOneDone (store: EmailStore) (id: EmailId) : EmailStore =
        let received =
            store.Pending
            |> List.tryFind (fun a -> a.Email.Id = id)
            |> Option.map (fun a -> a.Email.Received)
        match received with
        | None -> store
        | Some r ->
            { store with
                Pending = store.Pending |> List.filter (fun a -> a.Email.Id <> id)
                Completed = Map.add id r store.Completed }

    /// Check off several emails at once (e.g. "Dismiss all").
    let markDone (ids: EmailId list) (store: EmailStore) : EmailStore =
        List.fold markOneDone store ids

    let withSince (since: DateTimeOffset) (store: EmailStore) : EmailStore =
        { store with Since = Some since }

    /// The oldest receivedDateTime a restart could fetch again: the saved
    /// cursor less the longest possible look-back.
    let private earliestRefetch (store: EmailStore) : DateTimeOffset option =
        store.Since
        |> Option.map (fun s -> s - TimeSpan.FromHours(float Config.maxEmailLookbackHours))

    /// Forget checked-off emails older than the retention window, unless the
    /// next startup could still fetch them (they'd re-alert otherwise).
    let prune (now: DateTimeOffset) (store: EmailStore) : EmailStore =
        let retentionCutoff = now - completedRetention
        let cutoff =
            earliestRefetch store
            |> Option.fold (fun c e -> min c e) retentionCutoff
        { store with Completed = store.Completed |> Map.filter (fun _ r -> r >= cutoff) }

    /// The cursor moves every poll; only persist that movement once it's
    /// drifted this far, so an idle day isn't a write per poll. On restart
    /// the overlap and the Completed set cover the unsaved stretch.
    let cursorSaveInterval = TimeSpan.FromMinutes 10.0

    /// Does `current` differ enough from what's on disk (`saved`) to be
    /// worth writing? Any change to Pending/Completed always is.
    let needsSave (saved: EmailStore) (current: EmailStore) : bool =
        let cursorMoved =
            match saved.Since, current.Since with
            | None, Some _ -> true
            | Some s, Some c -> c - s >= cursorSaveInterval
            | _ -> false
        saved.Pending <> current.Pending
        || saved.Completed <> current.Completed
        || cursorMoved

    /// Where the first poll after launch should start: the saved cursor or
    /// `lookbackHours` ago, whichever is earlier. The cursor is never capped,
    /// however long the app was closed, so there is no gap between the last
    /// mail scanned and now; a large backlog pages in over several polls.
    /// Always scanning the full look-back as well catches mail that matched
    /// a rule added while the app was closed. Surfaced mail is de-duplicated
    /// by the Pending and Completed sets, so the re-scan never re-alerts.
    let startSince (now: DateTimeOffset) (lookbackHours: int) (store: EmailStore) =
        let lookbackStart = now - TimeSpan.FromHours(float lookbackHours)
        match store.Since with
        | Some s -> min lookbackStart s
        | None -> lookbackStart

    // ----- JSON (pure string <-> store)

    let private jsonOptions =
        JsonSerializerOptions(
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true)

    let private orEmpty (s: string) = if isNull s then "" else s

    let toJson (store: EmailStore) : string =
        let dto : StoreDto =
            { Since = (match store.Since with Some s -> Nullable s | None -> Nullable())
              Pending =
                store.Pending
                |> List.map (fun a ->
                    let (EmailId id) = a.Email.Id
                    { PendingDto.Id = id
                      Subject = a.Email.Subject
                      FromName = a.Email.FromName
                      FromAddress = a.Email.FromAddress
                      Received = a.Email.Received
                      WebLink = a.Email.WebLink |> Option.toObj
                      RuleName = a.RuleName })
                |> List.toArray
              Completed =
                store.Completed
                |> Map.toArray
                |> Array.map (fun (EmailId id, r) -> { CompletedDto.Id = id; Received = r }) }
        JsonSerializer.Serialize(dto, jsonOptions)

    /// Parse a saved store; anything unreadable yields the empty store
    /// rather than stopping the app.
    let ofJson (json: string) : EmailStore =
        try
            let dto = JsonSerializer.Deserialize<StoreDto>(json, jsonOptions)
            if isNull (box dto) then empty
            else
                let pending =
                    (if isNull dto.Pending then [||] else dto.Pending)
                    |> Array.filter (fun p -> not (isNull (box p)) && not (String.IsNullOrEmpty p.Id))
                    |> Array.map (fun p ->
                        { Email =
                            { Email.Id = EmailId p.Id
                              Subject = orEmpty p.Subject
                              FromName = orEmpty p.FromName
                              FromAddress = orEmpty p.FromAddress
                              // Recipients drive rule matching, which already
                              // ran before the email was persisted; no need to
                              // store or restore them.
                              Recipients = []
                              Preview = ""
                              Received = p.Received
                              WebLink =
                                if String.IsNullOrWhiteSpace p.WebLink then None
                                else Some p.WebLink }
                          RuleName = orEmpty p.RuleName })
                    |> Array.toList
                let completed =
                    (if isNull dto.Completed then [||] else dto.Completed)
                    |> Array.filter (fun c -> not (isNull (box c)) && not (String.IsNullOrEmpty c.Id))
                    |> Array.map (fun c -> EmailId c.Id, c.Received)
                    |> Map.ofArray
                { Since = Option.ofNullable dto.Since
                  Pending = pending
                  Completed = completed }
        with _ -> empty

    // ----- Disk

    let path = Path.Combine(Config.appDataDir, "email-reminders.json")

    let load () : EmailStore =
        try
            if File.Exists path then ofJson (File.ReadAllText path) else empty
        with _ -> empty

    /// Write via a temp file + move so a crash mid-write can't leave a
    /// truncated file behind.
    let save (store: EmailStore) : unit =
        Directory.CreateDirectory(Config.appDataDir) |> ignore
        let tmp = path + ".tmp"
        File.WriteAllText(tmp, toJson store)
        File.Move(tmp, path, true)
