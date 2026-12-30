module OutlookNotifier.Tests.TeamsLinkTests

open Xunit
open FsUnit.Xunit
open OutlookNotifier

let private context = "?context=%7b%22Tid%22%3a%22t1%22%2c%22Oid%22%3a%22o1%22%7d"

[<Fact>]
let ``chatUrl derives the meeting chat from a meetup-join link`` () =
    TeamsLink.chatUrl ("https://teams.microsoft.com/l/meetup-join/19%3ameeting_ABC123%40thread.v2/0" + context)
    |> should equal (Some("https://teams.microsoft.com/l/chat/19%3ameeting_ABC123%40thread.v2/conversations" + context))

[<Fact>]
let ``chatUrl works without a context query`` () =
    TeamsLink.chatUrl "https://teams.microsoft.com/l/meetup-join/19%3ameeting_ABC%40thread.v2/0"
    |> should equal (Some "https://teams.microsoft.com/l/chat/19%3ameeting_ABC%40thread.v2/conversations")

[<Fact>]
let ``chatUrl has none for a short meet link without a thread id`` () =
    TeamsLink.chatUrl "https://teams.microsoft.com/meet/2345678?p=abcdef" |> should equal None

[<Fact>]
let ``chatUrl has none for a non-Teams join link`` () =
    TeamsLink.chatUrl "https://zoom.us/j/123456789" |> should equal None
