namespace OutlookNotifier

open System
open System.Text.RegularExpressions

/// Pure helpers for opening an email's Graph webLink in the browser.
///
/// New Outlook registers itself as the Windows handler for Outlook web
/// links, and handed a deep link that way it fails to open the message
/// ("WebView2bridgeNotInitialized"). So the link goes straight to the default
/// browser, and loses the `exvsurl` flag that would otherwise make Outlook on
/// the web bounce the message back to the desktop app.
module EmailLink =

    /// The query flag asking Outlook on the web to hand off to the desktop app.
    let private desktopHandoffParam = "exvsurl"

    /// The placeholder a Windows shell `open` command uses for its argument.
    let private argumentPlaceholder = "%1"

    let private paramName (pair: string) = pair.Split('=').[0]

    let private isDesktopHandoff (pair: string) =
        String.Equals(paramName pair, desktopHandoffParam, StringComparison.OrdinalIgnoreCase)

    /// Drop the query parameters matching `exclude`, leaving every other
    /// parameter exactly as encoded.
    let private withoutParams (exclude: string -> bool) (url: string) =
        let fragmentAt = url.IndexOf '#'
        let beforeFragment, fragment =
            if fragmentAt < 0 then url, "" else url.Substring(0, fragmentAt), url.Substring fragmentAt
        match beforeFragment.IndexOf '?' with
        | -1 -> url
        | queryAt ->
            let path = beforeFragment.Substring(0, queryAt)
            let kept =
                beforeFragment.Substring(queryAt + 1).Split('&')
                |> Array.filter (fun pair -> pair <> "" && not (exclude pair))
            let query = if Array.isEmpty kept then "" else "?" + String.Join("&", kept)
            path + query + fragment

    let private isAbsoluteUrl (s: string) = Uri.TryCreate(s, UriKind.Absolute, ref null)

    /// The webLink as it should be opened in a browser: unchanged, minus the
    /// desktop hand-off flag.
    let forBrowser (webLink: string) : string =
        if isAbsoluteUrl webLink then withoutParams isDesktopHandoff webLink else webLink

    /// Split a shell command into its executable and the rest of the line.
    let private splitCommand (command: string) =
        if command.StartsWith "\"" then
            match command.IndexOf('"', 1) with
            | -1 -> command.Trim('"'), ""
            | closeAt -> command.Substring(1, closeAt - 1), command.Substring(closeAt + 1).Trim()
        else
            match command.IndexOf ' ' with
            | -1 -> command, ""
            | spaceAt -> command.Substring(0, spaceAt), command.Substring(spaceAt + 1).Trim()

    let private withUrl (url: string) (args: string) =
        if args.Contains argumentPlaceholder then args.Replace(argumentPlaceholder, url)
        else (args + " \"" + url + "\"").Trim()

    /// The executable and arguments that open `url` with a registered
    /// browser's `open` command (e.g. `"chrome.exe" --single-argument %1`).
    let launchFor (command: string) (url: string) : (string * string) option =
        match command.Trim() with
        | "" -> None
        | trimmed ->
            let exe, args = splitCommand trimmed
            if String.IsNullOrWhiteSpace exe then None else Some(exe, withUrl url args)

    /// The reason address GitHub cc's on every notification in a pull request
    /// thread once your review has been requested. It marks the thread, not
    /// the request itself (rules use the body for that), which is all the
    /// link needs: every email in the thread is about that pull request.
    let private reviewRequestedAddress = "review_requested@noreply.github.com"

    let private gitHubOrigin = "https://github.com/"

    /// GitHub's pull request notification subject, "[owner/repo] Title (PR #123)",
    /// optionally prefixed with "Re: ".
    let private pullRequestSubject =
        Regex(@"^(?:Re:\s*)?\[(?<repo>[\w.-]+/[\w.-]+)\].*\(PR #(?<number>\d+)\)\s*$", RegexOptions.IgnoreCase)

    let private isReviewRequestThread (recipients: string list) =
        recipients
        |> List.exists (fun r -> String.Equals(r, reviewRequestedAddress, StringComparison.OrdinalIgnoreCase))

    let private pullRequestInSubject (subject: string) =
        match pullRequestSubject.Match(if isNull subject then "" else subject) with
        | m when m.Success ->
            let repo, number = m.Groups.["repo"].Value, m.Groups.["number"].Value
            Some $"{gitHubOrigin}{repo}/pull/{number}"
        | _ -> None

    /// The pull request a GitHub review request thread email is about, so
    /// opening the reminder goes straight to the PR instead of the email.
    let pullRequestUrl (subject: string) (recipients: string list) : string option =
        if isReviewRequestThread recipients then pullRequestInSubject subject else None

    /// Whether a reminder's link opens a GitHub pull request rather than an email.
    let isPullRequest (url: string) =
        not (isNull url) && url.StartsWith(gitHubOrigin, StringComparison.OrdinalIgnoreCase)
