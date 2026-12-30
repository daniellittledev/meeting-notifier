module OutlookNotifier.Tests.TeamsLinkTests

open Xunit
open FsUnit.Xunit
open OutlookNotifier

/// The joinWebUrl and webUrl of one meeting chat, from Graph's "Get chat" docs.
let private documentedJoinUrl =
    "https://teams.microsoft.com/l/meetup-join/19%3Ameeting_YDZlYTYxOWUtYzdlMi00ZmMxLWIxMTAtN2YzODZlZjAxYzI4%40thread.v2/0?context=%7b%22Tid%22%3a%222432b57b-0abd-43db-aa7b-16eadd115d34%22%2c%22Oid%22%3a%22bfb5bb25-3a8d-487d-9828-7875ced51a30%22%7d"
let private documentedChatUrl =
    "https://teams.microsoft.com/l/chat/19%3Ameeting_YDZlYTYxOWUtYzdlMi00ZmMxLWIxMTAtN2YzODZlZjAxYzI4%40thread.v2/0?tenantId=2432b57b-0abd-43db-aa7b-16eadd115d34"

[<Fact>]
let ``chatUrl matches the chat link Graph gives for the same meeting`` () =
    TeamsLink.chatUrl documentedJoinUrl |> should equal (Some documentedChatUrl)

[<Fact>]
let ``chatUrl leaves the tenant out when the join link has no context`` () =
    TeamsLink.chatUrl "https://teams.microsoft.com/l/meetup-join/19%3ameeting_ABC%40thread.v2/0"
    |> should equal (Some "https://teams.microsoft.com/l/chat/19%3ameeting_ABC%40thread.v2/0")

[<Fact>]
let ``chatUrl has none for a short meet link without a thread id`` () =
    TeamsLink.chatUrl "https://teams.microsoft.com/meet/2345678?p=abcdef" |> should equal None

[<Fact>]
let ``chatUrl has none for a non-Teams join link`` () =
    TeamsLink.chatUrl "https://zoom.us/j/123456789" |> should equal None
