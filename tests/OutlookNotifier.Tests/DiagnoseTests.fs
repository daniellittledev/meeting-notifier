module OutlookNotifier.Tests.DiagnoseTests

open System
open Xunit
open FsUnit.Xunit
open OutlookNotifier
open OutlookNotifier.Domain

let private folder id name parent = { FolderId = id; DisplayName = name; ParentFolderId = parent }

let private folders =
    [ folder "root-inbox" "Inbox" "msgroot"
      folder "gh" "GitHub" "root-inbox"
      folder "arch" "Archive" "msgroot" ]

[<Fact>]
let ``folderPaths spells out each folder's ancestors`` () =
    let paths = Diagnose.folderPaths folders
    paths.["gh"] |> should equal "Inbox/GitHub"
    paths.["arch"] |> should equal "Archive"

[<Fact>]
let ``report flags a configured folder that doesn't exist`` () =
    let diagnosis = { Folders = folders; ScannedFolders = [] }
    Diagnose.report "configured" [] [ "Github Notifications" ] DateTimeOffset.Now diagnosis
    |> should haveSubstring "\"Github Notifications\" -> NOT FOUND"

[<Fact>]
let ``report calls a configured Inbox always scanned, not missing`` () =
    let diagnosis = { Folders = folders; ScannedFolders = [] }
    let text = Diagnose.report "configured" [] [ "Inbox"; "GitHub" ] DateTimeOffset.Now diagnosis
    text |> should haveSubstring "\"Inbox\" -> Inbox (always scanned)"
    text |> should haveSubstring "\"GitHub\" -> Inbox/GitHub"
    text |> should haveSubstring "Inbox/GitHub  <- scanned"
    text |> should haveSubstring "  Inbox  <- always scanned"

[<Fact>]
let ``report names where its rules came from`` () =
    let diagnosis = { Folders = folders; ScannedFolders = [] }
    Diagnose.report "from C:\\rules.json" [] [] DateTimeOffset.Now diagnosis
    |> should haveSubstring "Rules: from C:\\rules.json"

[<Fact>]
let ``report shows which rule criterion failed for each email`` () =
    let email =
        { Id = EmailId "1"; Subject = "Re: [org/repo] Fix (PR #7)"; FromName = "Tom"
          FromAddress = "notifications@github.com"; Recipients = []; Preview = "@tom commented"
          Received = DateTimeOffset.Now; WebLink = None }
    let rule : Config.EmailRule =
        { Name = "Reviews"; From = "notifications@github.com"; RecipientContains = ""
          SubjectContains = ""; BodyContains = "requested your review on"
          SubjectExcludesPrefix = ""; Disabled = false }
    let diagnosis = { Folders = folders; ScannedFolders = [ "gh", Ok([ email ], false) ] }
    let text = Diagnose.report "configured" [ rule ] [ "GitHub" ] DateTimeOffset.Now diagnosis
    text |> should haveSubstring "== Inbox/GitHub: 1 emails, 0 match an enabled rule"
    text |> should haveSubstring "no match Reviews: + From notifications@github.com; - Body requested your review on"
