namespace OutlookNotifier

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.Json.Serialization.Custom

/// Loads and persists the on-disk JSON configuration at
/// `%APPDATA%\OutlookNotifier\config.json`.
module Config =

    /// A rule that turns a matching incoming email into a check-off reminder.
    /// `From`, `RecipientContains`, `SubjectContains` and `BodyContains` are case-insensitive
    /// partial matches; every criterion that is set must match. A rule with no
    /// matching criterion set is ignored.
    [<CLIMutable>]
    type EmailRule =
        { Name: string
          /// Matched against the sender's address and display name, e.g.
          /// "notifications@github.com" or just "github.com". A comma-separated
          /// list matches when any one term hits — e.g. two GitHub authors who
          /// share the notifications@github.com address but differ by name.
          From: string
          /// Matched against the To and Cc recipients' addresses and display
          /// names, e.g. GitHub's reason address
          /// "approval_requested@noreply.github.com" (which rides in Cc).
          RecipientContains: string
          SubjectContains: string
          /// Matched against the start of the body (~255 chars). GitHub
          /// threads every notification for a PR under one "Re:" subject and
          /// keeps the review_requested reason on all of them; only the body
          /// says what happened, e.g. "requested your review on".
          BodyContains: string
          /// Reply/forward prefixes to skip, comma-separated (e.g. "Re:, Fwd:").
          /// A match is rejected when the subject starts with any listed term.
          /// This only narrows a rule; it never makes one active on its own.
          SubjectExcludesPrefix: string
          /// Parks a rule without deleting it: a disabled rule never raises a
          /// reminder but can still be dry-run. Negative so a rule saved before
          /// this existed (missing key, so false) stays enabled.
          Disabled: bool }

    [<CLIMutable>]
    type AppConfig =
        { ClientId: string
          TenantId: string
          /// Minutes before start for the always-on final reminder. The
          /// initial reminder comes from each meeting's own Outlook setting.
          FinalReminderMinutes: int
          AudioDeviceName: string
          PollIntervalSeconds: int
          KeepOnTop: bool
          SoundEnabled: bool
          /// When true, only the final reminder chimes; earlier reminders
          /// show silently.
          SoundOnFinalOnly: bool
          Volume: int
          /// Rules for emails to surface as reminders. Empty disables email
          /// polling entirely (and the Mail.Read permission isn't requested).
          EmailRules: EmailRule[]
          /// How many hours back every startup scans for matching emails, on
          /// top of resuming from the saved cursor, so mail that landed
          /// overnight or while the app was closed is always picked up.
          /// Already-surfaced mail is de-duplicated, so re-scanning is safe.
          EmailLookbackHours: int
          /// Extra folders (by display name, case-insensitive) to scan for
          /// reminders in addition to the Inbox. Empty means Inbox only. A
          /// sub-folder is only scanned when it's named here in its own right.
          EmailIncludedFolders: string[]
          /// Keep a GitHub pull request's row once it's merged or closed, until
          /// it's checked off. Negative so a config saved before this existed
          /// (missing key, so false) removes finished rows, the default.
          KeepFinishedPullRequests: bool
          /// When true, a single left-click on the tray icon opens the
          /// Settings window; otherwise it just shows the context menu.
          TrayClickOpensSettings: bool
          /// Email reminders are silent to-dos by default. When true they get
          /// their own soft chime, independent of the meeting-reminder sound.
          EmailSoundEnabled: bool
          /// Volume (0-100) for the email reminder chime, kept separate from
          /// the meeting-reminder `Volume`.
          EmailVolume: int }

    let appDataDir =
        let root = Environment.GetFolderPath Environment.SpecialFolder.ApplicationData
        Path.Combine(root, "OutlookNotifier")

    let configPath = Path.Combine(appDataDir, "config.json")

    let msalCachePath = Path.Combine(appDataDir, "msal.cache")

    /// The app was previously called "Meeting Notifier" and stored its state
    /// under %APPDATA%\MeetingNotifier. On the first run after the rename,
    /// carry the existing config and cached sign-in across so users keep their
    /// settings and don't have to re-authenticate.
    let private legacyAppDataDir =
        let root = Environment.GetFolderPath Environment.SpecialFolder.ApplicationData
        Path.Combine(root, "MeetingNotifier")

    /// The look-back is a safety re-scan on top of the cursor, so it needn't
    /// reach far; capping it keeps a startup re-scan cheap.
    let maxEmailLookbackHours = 72

    let private defaults : AppConfig =
        { ClientId = ""
          TenantId = ""
          FinalReminderMinutes = 2
          AudioDeviceName = ""
          PollIntervalSeconds = 60
          KeepOnTop = true
          SoundEnabled = true
          SoundOnFinalOnly = false
          Volume = 70
          EmailRules = [||]
          EmailLookbackHours = 24
          EmailIncludedFolders = [||]
          KeepFinishedPullRequests = false
          TrayClickOpensSettings = true
          EmailSoundEnabled = false
          EmailVolume = 50 }

    let private jsonOptions () =
        let opts =
            JsonSerializerOptions(
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true
            )
        opts.Converters.Add(OptionJsonConverter())
        opts

    let private ensureDir () =
        if not (Directory.Exists appDataDir) then
            Directory.CreateDirectory appDataDir |> ignore

    /// Copy config and MSAL cache from the pre-rename folder when the new one
    /// has no config yet. Best-effort: a failure just means a fresh first run.
    let private migrateLegacy () =
        try
            let legacyConfig = Path.Combine(legacyAppDataDir, "config.json")
            if not (File.Exists configPath) && File.Exists legacyConfig then
                ensureDir ()
                File.Copy(legacyConfig, configPath, false)
                // A pre-rename config predates the tray-click setting, whose
                // intended default is "on"; a missing JSON bool would load as
                // false, so set it explicitly when the key is absent.
                let raw = File.ReadAllText configPath
                if not (raw.Contains "trayClickOpensSettings") then
                    try
                        let migrated =
                            JsonSerializer.Deserialize<AppConfig>(raw, jsonOptions ())
                        File.WriteAllText(
                            configPath,
                            JsonSerializer.Serialize(
                                { migrated with TrayClickOpensSettings = true },
                                jsonOptions ()))
                    with _ -> ()
                let legacyCache = Path.Combine(legacyAppDataDir, "msal.cache")
                if File.Exists legacyCache && not (File.Exists msalCachePath) then
                    File.Copy(legacyCache, msalCachePath, false)
        with _ -> ()

    /// An app registration's Application (client) ID is always a GUID; checking
    /// it up front catches a bad paste before the browser opens on an error.
    let isClientId (value: string) : bool =
        not (isNull value) && fst (Guid.TryParse(value.Trim()))

    /// Pure normalisation of a freshly-deserialised config: replace nulls,
    /// default a non-positive final-reminder window, and clamp the poll
    /// interval so it's never slower than that window — otherwise a tick could
    /// step clean over it and miss the final alert entirely. Kept pure so it
    /// can be unit-tested.
    let sanitize (cfg: AppConfig) : AppConfig =
        let finalMinutes =
            if cfg.FinalReminderMinutes <= 0 then defaults.FinalReminderMinutes
            else cfg.FinalReminderMinutes
        let configuredPoll =
            if cfg.PollIntervalSeconds <= 0 then defaults.PollIntervalSeconds
            else cfg.PollIntervalSeconds
        let finalWindowSecs = finalMinutes * 60
        let poll = max 1 (min configuredPoll finalWindowSecs)
        let volume = max 0 (min 100 cfg.Volume)
        let orEmpty (s: string) = if isNull s then "" else s
        let rules =
            (if isNull cfg.EmailRules then [||] else cfg.EmailRules)
            |> Array.filter (fun r -> not (isNull (box r)))
            |> Array.map (fun r ->
                { Name = orEmpty r.Name
                  From = orEmpty r.From
                  RecipientContains = orEmpty r.RecipientContains
                  SubjectContains = orEmpty r.SubjectContains
                  BodyContains = orEmpty r.BodyContains
                  SubjectExcludesPrefix = orEmpty r.SubjectExcludesPrefix
                  Disabled = r.Disabled })
        // A missing field deserialises to 0 (including configs that predate
        // hours and still carry emailLookbackMinutes), so treat non-positive
        // as "use the default" rather than "no lookback".
        let lookback =
            if cfg.EmailLookbackHours <= 0 then defaults.EmailLookbackHours
            else min maxEmailLookbackHours cfg.EmailLookbackHours
        { cfg with
            FinalReminderMinutes = finalMinutes
            PollIntervalSeconds = poll
            Volume = volume
            // A missing field deserialises to 0. The email chime is muted with
            // its own toggle rather than a zero volume, so non-positive means
            // "use the default", like EmailLookbackHours.
            EmailVolume =
                if cfg.EmailVolume <= 0 then defaults.EmailVolume
                else min 100 cfg.EmailVolume
            EmailRules = rules
            EmailLookbackHours = lookback
            EmailIncludedFolders =
                (if isNull cfg.EmailIncludedFolders then [||] else cfg.EmailIncludedFolders)
                |> Array.filter (String.IsNullOrWhiteSpace >> not)
                |> Array.map (fun f -> f.Trim())
            ClientId = (if isNull cfg.ClientId then "" else cfg.ClientId)
            TenantId = (if isNull cfg.TenantId then "" else cfg.TenantId)
            AudioDeviceName =
                (if isNull cfg.AudioDeviceName then "" else cfg.AudioDeviceName) }

    /// Parse a JSON array of rules (the shape of `emailRules`), cleaned up
    /// the same way as the config's own rules. Lets `--diagnose` try rules
    /// without touching the live config.
    let parseRules (json: string) : Result<EmailRule[], string> =
        try
            let rules = JsonSerializer.Deserialize<EmailRule[]>(json, jsonOptions ())
            if isNull rules then Error "expected a JSON array of rules"
            else Ok (sanitize { defaults with EmailRules = rules }).EmailRules
        with :? JsonException as ex ->
            Error $"expected a JSON array of rules (the shape of emailRules): {ex.Message}"

    let save (cfg: AppConfig) : unit =
        ensureDir ()
        let json = JsonSerializer.Serialize(cfg, jsonOptions ())
        File.WriteAllText(configPath, json)

    /// Load the config; if the file is missing or unparseable, write a
    /// default file and return the defaults. Intentionally permissive so
    /// the first-run experience just works.
    let loadOrDefault () : AppConfig =
        ensureDir ()
        migrateLegacy ()
        if not (File.Exists configPath) then
            save defaults
            defaults
        else
            try
                let json = File.ReadAllText configPath
                let cfg = JsonSerializer.Deserialize<AppConfig>(json, jsonOptions ())
                // Guard against obviously bad values coming out of JSON.
                sanitize cfg
            with _ ->
                defaults
