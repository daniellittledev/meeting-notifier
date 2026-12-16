module OutlookNotifier.Tests.GraphParsingTests

open System
open Xunit
open FsUnit.Xunit
open OutlookNotifier
open OutlookNotifier.Domain

[<Fact>]
let ``parseGraphDateTime reads a UTC value as a zero-offset DateTimeOffset`` () =
    let dt : GraphParsing.GraphDateTimeTz =
        { dateTime = "2026-04-15T10:00:00.0000000"; timeZone = "UTC" }
    let result = GraphParsing.parseGraphDateTime dt
    result.Offset |> should equal TimeSpan.Zero
    result.UtcDateTime
        |> should equal (DateTime(2026, 4, 15, 10, 0, 0, DateTimeKind.Utc))

[<Fact>]
let ``parseGraphDateTime returns MinValue for a null payload`` () =
    let nullDt = Unchecked.defaultof<GraphParsing.GraphDateTimeTz>
    GraphParsing.parseGraphDateTime nullDt |> should equal DateTimeOffset.MinValue

[<Fact>]
let ``toDomain substitutes a placeholder subject and tolerates null sub-objects`` () =
    let ev : GraphParsing.GraphEvent =
        { id = "abc"
          subject = null
          start = { dateTime = "2026-04-15T10:00:00.0000000"; timeZone = "UTC" }
          ``end`` = { dateTime = "2026-04-15T10:30:00.0000000"; timeZone = "UTC" }
          location = Unchecked.defaultof<GraphParsing.GraphLocation>
          onlineMeeting = Unchecked.defaultof<GraphParsing.GraphOnlineMeeting>
          isCancelled = false
          isReminderOn = true
          reminderMinutesBeforeStart = 15 }
    let m = GraphParsing.toDomain ev
    m.Subject |> should equal "(no subject)"
    m.Location |> should equal None
    m.JoinUrl |> should equal None
    m.Id |> should equal (MeetingId "abc")
    m.IsReminderOn |> should be True
    m.ReminderMinutesBeforeStart |> should equal 15

[<Fact>]
let ``parsePage parses meetings and reports no nextLink`` () =
    let body =
        """{ "value": [
              { "id": "m1",
                "subject": "Standup",
                "start": { "dateTime": "2026-04-15T10:00:00.0000000", "timeZone": "UTC" },
                "end": { "dateTime": "2026-04-15T10:30:00.0000000", "timeZone": "UTC" },
                "location": { "displayName": "Room 1" },
                "onlineMeeting": { "joinUrl": "https://teams.example/join" },
                "isReminderOn": true,
                "reminderMinutesBeforeStart": 15,
                "isCancelled": false } ] }"""
    let meetings, next = GraphParsing.parsePage body
    meetings |> List.length |> should equal 1
    next |> should equal None
    let m = meetings.Head
    m.Subject |> should equal "Standup"
    m.Location |> should equal (Some "Room 1")
    m.JoinUrl |> should equal (Some "https://teams.example/join")
    m.IsReminderOn |> should be True
    m.ReminderMinutesBeforeStart |> should equal 15

[<Fact>]
let ``parsePage defaults reminder fields when absent`` () =
    let body =
        """{ "value": [
              { "id": "m1",
                "subject": "No reminder fields",
                "start": { "dateTime": "2026-04-15T10:00:00.0000000", "timeZone": "UTC" },
                "end": { "dateTime": "2026-04-15T10:30:00.0000000", "timeZone": "UTC" },
                "isCancelled": false } ] }"""
    let meetings, _ = GraphParsing.parsePage body
    let m = meetings.Head
    m.IsReminderOn |> should be False
    m.ReminderMinutesBeforeStart |> should equal 0

[<Fact>]
let ``parsePage surfaces the odata nextLink for pagination`` () =
    let body =
        """{ "value": [], "@odata.nextLink": "https://graph.microsoft.com/next-page" }"""
    let meetings, next = GraphParsing.parsePage body
    meetings |> should be Empty
    next |> should equal (Some "https://graph.microsoft.com/next-page")

[<Fact>]
let ``buildUrl emits the UTC window and select/top parameters`` () =
    let startT = DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero)
    let endT = DateTimeOffset(2026, 4, 16, 10, 0, 0, TimeSpan.Zero)
    let url = GraphParsing.buildUrl startT endT
    url |> should haveSubstring "startDateTime=2026-04-15T10:00:00Z"
    url |> should haveSubstring "endDateTime=2026-04-16T10:00:00Z"
    url |> should haveSubstring "$top=50"

[<Fact>]
let ``parseMessagesPage maps sender, received time, link and folder`` () =
    let body =
        """{ "value": [
              { "id": "AAMk1",
                "subject": "[org/repo] Review requested on #42",
                "from": { "emailAddress": { "name": "GitHub", "address": "notifications@github.com" } },
                "toRecipients": [ { "emailAddress": { "name": "org/repo", "address": "repo@noreply.github.com" } } ],
                "ccRecipients": [ { "emailAddress": { "name": "Approval requested", "address": "approval_requested@noreply.github.com" } } ],
                "receivedDateTime": "2026-04-15T10:05:00Z",
                "internetMessageId": "<msg-abc@github.com>",
                "bodyPreview": "@octocat requested your review on: org/repo#42",
                "webLink": "https://outlook.office365.com/owa/?ItemID=AAMk1",
                "parentFolderId": "inbox-id" } ],
            "@odata.nextLink": "https://graph.microsoft.com/next" }"""
    let emails, next = GraphParsing.parseMessagesPage body
    next |> should equal (Some "https://graph.microsoft.com/next")
    let folder, e = emails.Head
    folder |> should equal "inbox-id"
    // Identity is the RFC Message-ID, stable across folder moves, not the
    // Graph store id (which changes on move and whose webLink is requested
    // without the immutable-id header so the Open link actually works).
    e.Id |> should equal (EmailId "<msg-abc@github.com>")
    e.FromName |> should equal "GitHub"
    e.FromAddress |> should equal "notifications@github.com"
    e.Recipients
    |> should equal
        [ "org/repo"; "repo@noreply.github.com"
          "Approval requested"; "approval_requested@noreply.github.com" ]
    e.Received |> should equal (DateTimeOffset(2026, 4, 15, 10, 5, 0, TimeSpan.Zero))
    e.WebLink |> should equal (Some "https://outlook.office365.com/owa/?ItemID=AAMk1")
    e.Preview |> should equal "@octocat requested your review on: org/repo#42"

[<Fact>]
let ``parseMessagesPage links a GitHub review request to the pull request`` () =
    let body =
        """{ "value": [
              { "id": "AAMk3",
                "subject": "[org/repo] Fix the thing (PR #42)",
                "ccRecipients": [ { "emailAddress": { "name": "Review requested", "address": "review_requested@noreply.github.com" } } ],
                "receivedDateTime": "2026-04-15T10:05:00Z",
                "webLink": "https://outlook.office365.com/owa/?ItemID=AAMk3" } ] }"""
    let emails, _ = GraphParsing.parseMessagesPage body
    let _, e = emails.Head
    e.WebLink |> should equal (Some "https://github.com/org/repo/pull/42")

[<Fact>]
let ``parseMessagesPage tolerates a missing sender and subject`` () =
    let body =
        """{ "value": [ { "id": "AAMk2", "receivedDateTime": "2026-04-15T10:05:00Z" } ] }"""
    let emails, _ = GraphParsing.parseMessagesPage body
    let _, e = emails.Head
    e.Subject |> should equal "(no subject)"
    e.FromAddress |> should equal ""
    e.Recipients |> should be Empty
    e.Preview |> should equal ""
    e.WebLink |> should equal None

[<Fact>]
let ``parseMessagesPage falls back to the Graph id when internetMessageId is absent`` () =
    let body =
        """{ "value": [ { "id": "AAMk2", "receivedDateTime": "2026-04-15T10:05:00Z" } ] }"""
    let emails, _ = GraphParsing.parseMessagesPage body
    let _, e = emails.Head
    e.Id |> should equal (EmailId "AAMk2")

[<Fact>]
let ``buildMessagesUrl scopes to the folder and filters by received time`` () =
    let url = GraphParsing.buildMessagesUrl "inbox" (DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero))
    url |> should startWith "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages?$filter="
    url |> should haveSubstring "receivedDateTime%20ge%202026-04-15T10%3A00%3A00Z"
    url |> should haveSubstring "isDraft%20eq%20false"
    url |> should haveSubstring "internetMessageId"
    url |> should haveSubstring "$orderby=receivedDateTime asc"

[<Fact>]
let ``parseFoldersPage maps folders with child counts`` () =
    let body =
        """{ "value": [
              { "id": "f1", "displayName": "Deleted Items", "parentFolderId": "root", "childFolderCount": 2 },
              { "id": "f2", "displayName": null, "parentFolderId": "root", "childFolderCount": 0 } ],
            "@odata.nextLink": "https://graph.microsoft.com/next" }"""
    let folders, next = GraphParsing.parseFoldersPage body
    next |> should equal (Some "https://graph.microsoft.com/next")
    folders
    |> should equal
        [ { FolderId = "f1"; DisplayName = "Deleted Items"; ParentFolderId = "root" }, 2
          { FolderId = "f2"; DisplayName = ""; ParentFolderId = "root" }, 0 ]

[<Fact>]
let ``buildChildFoldersUrl escapes the folder id`` () =
    GraphParsing.buildChildFoldersUrl "AAMk=/x"
    |> should haveSubstring "/mailFolders/AAMk%3D%2Fx/childFolders"
