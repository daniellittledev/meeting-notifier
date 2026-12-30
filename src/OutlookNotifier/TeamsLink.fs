namespace OutlookNotifier

open System
open System.Text.RegularExpressions

/// Pure helpers for Teams meeting links.
///
/// Graph's event resource only exposes the join URL, not the meeting's chat
/// thread. Classic join URLs embed that thread id, so the chat link is derived
/// from it. Newer short links (`/meet/<id>`) carry no thread id and get none.
module TeamsLink =

    /// `/l/meetup-join/<thread id>/<message id>?context=<json>`, thread id
    /// still percent-encoded as it appears in the join URL.
    let private meetupJoin =
        Regex(@"^https://teams\.microsoft\.com/l/meetup-join/(?<thread>[^/?#]+)/", RegexOptions.IgnoreCase)

    /// The organiser's tenant, from the join URL's decoded `context` JSON.
    let private contextTenant =
        Regex(@"""Tid""\s*:\s*""(?<tenant>[0-9a-f-]+)""", RegexOptions.IgnoreCase)

    let private isMeetingThread (encodedThread: string) =
        Uri.UnescapeDataString(encodedThread).StartsWith("19:meeting_", StringComparison.OrdinalIgnoreCase)

    let private tenantQuery (joinUrl: string) =
        match contextTenant.Match(Uri.UnescapeDataString joinUrl) with
        | m when m.Success -> "?tenantId=" + m.Groups.["tenant"].Value
        | _ -> ""

    /// The meeting chat's link, in the form Graph gives as a chat's `webUrl`.
    /// It names the tenant because the meeting may belong to another one.
    let chatUrl (joinUrl: string) : string option =
        match meetupJoin.Match joinUrl with
        | m when m.Success && isMeetingThread m.Groups.["thread"].Value ->
            Some $"""https://teams.microsoft.com/l/chat/{m.Groups.["thread"].Value}/0{tenantQuery joinUrl}"""
        | _ -> None
