namespace OutlookNotifier

open System
open System.Net.Http
open System.Threading
open System.Windows.Forms

/// Entry point — minimal wiring. Everything interesting lives in the
/// modules this composes.
module Program =

    [<System.Runtime.InteropServices.DllImport("kernel32.dll")>]
    extern bool private AttachConsole(int processId)

    let private attachParentConsole = -1

    let private defaultDiagnoseHours = 24

    type private DiagnoseArgs =
        { Hours: int
          /// A JSON file of rules to try in place of the configured ones.
          RulesFile: string option }

    /// The report holds mail content, so it lives in the local (not
    /// roaming) profile and never syncs to other machines.
    let private diagnoseReportPath =
        let root = Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
        IO.Path.Combine(root, "OutlookNotifier", "diagnose.txt")

    let private loadRules (args: DiagnoseArgs) (cfg: Config.AppConfig) =
        match args.RulesFile with
        | None -> Ok(cfg.EmailRules, "configured")
        | Some path when not (IO.File.Exists path) -> Error $"rules file not found: {path}"
        | Some path ->
            Config.parseRules (IO.File.ReadAllText path)
            |> Result.map (fun rules -> rules, $"from {IO.Path.GetFullPath path}")
            |> Result.mapError (fun msg -> $"{path}: {msg}")

    let private requireSignInIds (cfg: Config.AppConfig) =
        if String.IsNullOrWhiteSpace cfg.ClientId || String.IsNullOrWhiteSpace cfg.TenantId then
            Error "no client or tenant id configured. Run the app normally once to set it up."
        else Ok cfg

    let private fetchDiagnosis (cfg: Config.AppConfig) (since: DateTimeOffset) =
        async {
            let! token = Auth.createProvider cfg
            use http = new HttpClient(Timeout = TimeSpan.FromSeconds 60.0)
            return! GraphClient.diagnoseMail http token (List.ofArray cfg.EmailIncludedFolders) since
        }
        |> Async.RunSynchronously

    let private writeReport (text: string) =
        IO.Directory.CreateDirectory(IO.Path.GetDirectoryName diagnoseReportPath) |> ignore
        IO.File.WriteAllText(diagnoseReportPath, text)
        Console.Out.Write text
        Console.Out.WriteLine(sprintf "%sReport saved to %s" Environment.NewLine diagnoseReportPath)

    /// `--diagnose [hours] [--rules file.json]`: print what the email rules
    /// see in the mailbox over the last `hours`, without starting the tray
    /// or raising reminders. Signs in silently with the cached account, so
    /// run the app normally once first. Every failure ends in one message
    /// and exit code 1.
    let private runDiagnose (args: DiagnoseArgs) : int =
        let since = DateTimeOffset.Now - TimeSpan.FromHours(float args.Hours)
        let outcome =
            try
                let cfg = Config.loadOrDefault ()
                requireSignInIds cfg
                |> Result.bind (fun cfg -> loadRules args cfg |> Result.map (fun rules -> cfg, rules))
                |> Result.bind (fun (cfg, (rules, source)) ->
                    fetchDiagnosis cfg since
                    |> Result.map (fun diagnosis ->
                        Diagnose.report
                            source (List.ofArray rules) (List.ofArray cfg.EmailIncludedFolders) since diagnosis))
            with ex -> Error ex.Message
        match outcome with
        | Ok text ->
            writeReport text
            0
        | Error msg ->
            eprintfn "Diagnose failed: %s" msg
            1

    let private diagnoseUsage = "usage: OutlookNotifier.exe --diagnose [hours] [--rules file.json]"

    /// None when not a diagnose run; otherwise the parsed arguments, or an
    /// error for anything unrecognised so a typo can't silently fall back to
    /// the live rules.
    let private parseDiagnoseArgs (argv: string[]) : Result<DiagnoseArgs, string> option =
        let rec parse args (acc: DiagnoseArgs) =
            match args with
            | [] -> Ok acc
            | "--rules" :: path :: rest when not (path.StartsWith "--") ->
                parse rest { acc with RulesFile = Some path }
            | "--rules" :: _ -> Error "--rules needs a file path"
            | h :: rest ->
                match Int32.TryParse h with
                | true, hours when hours > 0 -> parse rest { acc with Hours = hours }
                | _ -> Error $"unrecognised argument: {h}"
        match List.ofArray argv with
        | "--diagnose" :: rest -> Some(parse rest { Hours = defaultDiagnoseHours; RulesFile = None })
        | _ -> None

    [<EntryPoint; STAThread>]
    let main argv =
        // Must run before anything else: during install/update/uninstall
        // Velopack invokes the exe with hook arguments, services them, and
        // exits. On a normal launch this is a cheap no-op.
        Velopack.VelopackApp.Build().Run()

        match parseDiagnoseArgs argv with
        | Some parsed ->
            // A WinExe has no console of its own; borrow the terminal's.
            AttachConsole attachParentConsole |> ignore
            match parsed with
            | Ok args -> runDiagnose args
            | Error msg ->
                eprintfn "%s%s%s" msg Environment.NewLine diagnoseUsage
                1
        | None ->

            Application.EnableVisualStyles()
            Application.SetCompatibleTextRenderingDefault(false)
            Application.SetHighDpiMode(HighDpiMode.SystemAware) |> ignore

            let loaded = Config.loadOrDefault ()

            // First run (or a config still missing its auth IDs): collect the
            // Microsoft Entra values via a dialog rather than making the user hand-edit
            // JSON. None means the user cancelled, so there's nothing to run.
            let cfgOpt =
                if String.IsNullOrWhiteSpace loaded.ClientId
                   || String.IsNullOrWhiteSpace loaded.TenantId then
                    match SetupWindow.show loaded with
                    | Some(clientId, tenantId) ->
                        let updated =
                            { loaded with ClientId = clientId; TenantId = tenantId }
                        Config.save updated
                        Some updated
                    | None -> None
                else
                    Some loaded

            match cfgOpt with
            | None -> 0
            | Some cfg ->
                // Build the MSAL token provider synchronously on the UI thread
                // so first-run interactive login blocks the tray from appearing
                // until consent is granted.
                let tokenProvider =
                    Async.RunSynchronously(Auth.createProvider cfg)

                // Warm up the token on a background thread; if interactive
                // login is needed the system browser will pop. Failures here
                // are surfaced on the first poll tick.
                Async.Start(async {
                    try
                        let! _ = tokenProvider.GetAccessToken()
                        return ()
                    with ex ->
                        eprintfn "initial token acquisition failed: %s" ex.Message
                })

                let http = new HttpClient()
                http.Timeout <- TimeSpan.FromSeconds 30.0

                let source =
                    GraphClient.GraphCalendarSource(http, tokenProvider)
                    :> GraphClient.ICalendarSource

                // Only poll mail when there are rules to match against.
                let mailSource =
                    if List.isEmpty (EmailRules.activeRules cfg.EmailRules) then None
                    else
                        Some(GraphClient.GraphMailSource(
                            http, tokenProvider, List.ofArray cfg.EmailIncludedFolders)
                             :> GraphClient.IMailSource)

                // Install a WinForms sync context so we can Post onto the UI
                // thread from the background polling loop.
                let uiContext = WindowsFormsSynchronizationContext()
                SynchronizationContext.SetSynchronizationContext uiContext

                use tray =
                    new TrayApp.TrayContext(cfg, source, mailSource, tokenProvider, uiContext)
                Application.Run(tray)
                http.Dispose()
                0
