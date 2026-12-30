namespace OutlookNotifier

open System
open System.Text.RegularExpressions
open OutlookNotifier.Domain

/// Pure recognition of GitHub notification emails: which pull request one is
/// about, and what happened to it.
module GitHubMail =

    let private notificationsAddress = "notifications@github.com"
    let private gitHubDomain = "@github.com"
    let private gitHubOrigin = "https://github.com/"

    let private orEmpty (s: string) = if isNull s then "" else s

    /// GitHub's pull request subject, "[owner/repo] Title (PR #123)",
    /// optionally prefixed with "Re: ".
    let private pullRequestSubject =
        Regex(@"^(?:Re:\s*)?\[(?<repo>[\w.-]+/[\w.-]+)\]\s*(?<title>.*?)\s*\(PR #(?<number>\d{1,9})\)\s*$", RegexOptions.IgnoreCase)

    /// "@someone requested your review on: ..." or, for a team,
    /// "@someone requested review from @org/team on: ...". The slash is what
    /// tells a team from another named person. Anchored to the start so a
    /// comment quoting the phrase isn't taken for a request.
    let private reviewRequest =
        Regex(@"^\s*@\S+ requested (?:your review on|review from [^:]*@[\w-]+/[\w.-]+[^:]* on):", RegexOptions.IgnoreCase)

    /// How a pull request reads in the list: its name, and "owner/repo #123".
    type Heading = { Title: string; Reference: string }

    let isGitHub (fromAddress: string) =
        (orEmpty fromAddress).Trim().EndsWith(gitHubDomain, StringComparison.OrdinalIgnoreCase)

    let private isNotification (fromAddress: string) =
        String.Equals((orEmpty fromAddress).Trim(), notificationsAddress, StringComparison.OrdinalIgnoreCase)

    /// The repository as GitHub spelled it, the pull request number and title.
    let private parseSubject (fromAddress: string) (subject: string) : (string * int * string) option =
        match pullRequestSubject.Match(orEmpty subject) with
        | m when m.Success && isNotification fromAddress ->
            Some(m.Groups.["repo"].Value, int m.Groups.["number"].Value, m.Groups.["title"].Value)
        | _ -> None

    /// The pull request an email is about, the same for every email in its thread.
    let pullRequestOf (fromAddress: string) (subject: string) : PullRequestId option =
        parseSubject fromAddress subject
        |> Option.map (fun (repo, number, _) -> { Repo = repo.ToLowerInvariant(); Number = number })

    /// What an email says happened to `pr`, read from the start of its body.
    /// `Active` covers comments, pushes and anything unrecognised.
    let statusOf (pr: PullRequestId) (preview: string) : PullRequestStatus =
        let text = orEmpty preview
        let startsWithEvent verb = Regex.IsMatch(text, $@"^\s*{verb} #{pr.Number}\b")
        if reviewRequest.IsMatch text then ReviewRequested
        elif startsWithEvent "Merged" then Merged
        elif startsWithEvent "Closed" then Closed
        else Active

    let pullRequestUrl (fromAddress: string) (subject: string) : string option =
        parseSubject fromAddress subject
        |> Option.map (fun (repo, number, _) -> $"{gitHubOrigin}{repo}/pull/{number}")

    /// Whether a reminder's link opens a GitHub pull request rather than an email.
    let isPullRequestUrl (url: string) =
        (orEmpty url).StartsWith(gitHubOrigin, StringComparison.OrdinalIgnoreCase)

    let headingOf (fromAddress: string) (subject: string) : Heading option =
        parseSubject fromAddress subject
        |> Option.map (fun (repo, number, title) -> { Title = title; Reference = $"{repo} #{number}" })
