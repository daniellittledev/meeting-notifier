module OutlookNotifier.Tests.GitHubMailTests

open Xunit
open FsUnit.Xunit
open OutlookNotifier
open OutlookNotifier.Domain

let private gitHub = "notifications@github.com"
let private pr : PullRequestId = { Repo = "org/my-repo"; Number = 42 }

[<Theory>]
[<InlineData("[org/my-repo] Fix the thing (PR #42)")>]
[<InlineData("Re: [org/my-repo] Fix the thing (PR #42)")>]
[<InlineData("RE: [Org/My-Repo] Renamed [beta] thing (PR #42)")>]
let ``pullRequestOf gives every email about a pull request the same identity`` (subject: string) =
    GitHubMail.pullRequestOf gitHub subject |> should equal (Some pr)

[<Fact>]
let ``pullRequestOf ignores other senders and other GitHub mail`` () =
    GitHubMail.pullRequestOf "someone@example.com" "[org/repo] Fix (PR #42)" |> should equal None
    GitHubMail.pullRequestOf gitHub "[org/repo] Broken (Issue #42)" |> should equal None
    GitHubMail.pullRequestOf gitHub "[org/repo] Run failed: CI" |> should equal None
    GitHubMail.pullRequestOf gitHub null |> should equal None

[<Theory>]
[<InlineData("@octocat requested your review on: org/my-repo#42 Fix the thing.")>]
[<InlineData("@octocat requested review from @org/team on: org/my-repo#42 Fix the thing.")>]
[<InlineData("@octocat requested review from @hubot, @org/team on: org/my-repo#42 Fix the thing.")>]
let ``statusOf recognises a request to you or a team`` (preview: string) =
    GitHubMail.statusOf pr preview |> should equal ReviewRequested

[<Fact>]
let ``statusOf recognises a merge and a close`` () =
    GitHubMail.statusOf pr "Merged #42 into main.\r\n\r\n—\r\nReply to this email" |> should equal Merged
    GitHubMail.statusOf pr "Closed #42.\r\n\r\n—\r\nReply to this email" |> should equal Closed

[<Theory>]
[<InlineData("@octocat requested review from @hubot on: org/my-repo#42 See @org/team notes.")>]
[<InlineData("@octocat commented on this pull request. Merged #42 into main.")>]
[<InlineData("@octocat commented: they requested your review on: org/my-repo#42")>]
[<InlineData("Merged #7 into main.")>]
[<InlineData("Closed #421.")>]
[<InlineData("")>]
[<InlineData(null)>]
let ``statusOf treats anything else as plain activity`` (preview: string) =
    GitHubMail.statusOf pr preview |> should equal Active

[<Fact>]
let ``pullRequestUrl links any pull request email to its pull request`` () =
    GitHubMail.pullRequestUrl gitHub "Re: [org/repo.js] Add [beta] flag (PR #7)"
    |> should equal (Some "https://github.com/org/repo.js/pull/7")
    GitHubMail.pullRequestUrl gitHub "[org/repo] Something else" |> should equal None

[<Fact>]
let ``isPullRequestUrl tells a GitHub link from an Outlook one`` () =
    GitHubMail.isPullRequestUrl "https://github.com/org/repo/pull/42" |> should be True
    GitHubMail.isPullRequestUrl "https://outlook.office365.com/owa/?ItemID=AAMk1" |> should be False
    GitHubMail.isPullRequestUrl null |> should be False

[<Fact>]
let ``isGitHub matches GitHub addresses only`` () =
    GitHubMail.isGitHub "Notifications@GitHub.com" |> should be True
    GitHubMail.isGitHub "noreply@github.com" |> should be True
    GitHubMail.isGitHub "someone@notgithub.com" |> should be False
    GitHubMail.isGitHub null |> should be False

[<Fact>]
let ``headingOf splits the pull request's name from where it lives`` () =
    let heading title reference : GitHubMail.Heading option = Some { Title = title; Reference = reference }
    GitHubMail.headingOf gitHub "Re: [Org/repo.js] Add [beta] flag (v2) (PR #7)"
    |> should equal (heading "Add [beta] flag (v2)" "Org/repo.js #7")
    GitHubMail.headingOf gitHub "[org/repo] (PR #7)" |> should equal (heading "" "org/repo #7")
    GitHubMail.headingOf gitHub "[org/repo] Run failed" |> should equal (None: GitHubMail.Heading option)
