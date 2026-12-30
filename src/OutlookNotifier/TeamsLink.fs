namespace OutlookNotifier

open System
open System.Text.RegularExpressions

/// Pure helpers for Teams meeting links.
///
/// Graph's event resource only exposes the join URL, not the meeting's chat
/// thread. Classic join URLs embed that thread id, so the chat link is derived
/// from it. Newer short links (`/meet/<id>`) carry no thread id and get none.
module TeamsLink =

    /// `/l/meetup-join/<thread id>/<message id>?<context>`, thread id still
    /// percent-encoded as it appears in the join URL.
    let private meetupJoin =
        Regex(@"^https://teams\.microsoft\.com/l/meetup-join/(?<thread>[^/?#]+)/[^?#]*(?<query>\?[^#]*)?",
              RegexOptions.IgnoreCase)

    let private isMeetingThread (encodedThread: string) =
        Uri.UnescapeDataString(encodedThread).StartsWith("19:meeting_", StringComparison.OrdinalIgnoreCase)

    /// The meeting chat's deep link, keeping the join URL's context so Teams
    /// opens it in the meeting's tenant.
    let chatUrl (joinUrl: string) : string option =
        let m = meetupJoin.Match joinUrl
        let thread = m.Groups.["thread"].Value
        if m.Success && isMeetingThread thread then
            Some(sprintf "https://teams.microsoft.com/l/chat/%s/conversations%s" thread m.Groups.["query"].Value)
        else
            None
