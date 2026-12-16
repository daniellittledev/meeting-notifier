namespace OutlookNotifier

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.Json.Serialization.Custom
open OutlookNotifier.Domain

/// Pure parsing of the Microsoft Graph /me/calendarView payload into domain
/// `Meeting` values. Deliberately free of any HTTP/auth dependency so the
/// DTO shape, the timezone handling, and the null-guards can be unit-tested
/// without faking the network.
module GraphParsing =

    // ----- DTOs matching the Graph /me/calendarView shape.

    [<CLIMutable>]
    type GraphDateTimeTz =
        { dateTime: string
          timeZone: string }

    [<CLIMutable>]
    type GraphLocation =
        { displayName: string }

    [<CLIMutable>]
    type GraphOnlineMeeting =
        { joinUrl: string }

    [<CLIMutable>]
    type GraphEvent =
        { id: string
          subject: string
          start: GraphDateTimeTz
          ``end``: GraphDateTimeTz
          location: GraphLocation
          onlineMeeting: GraphOnlineMeeting
          isCancelled: bool
          isReminderOn: bool
          reminderMinutesBeforeStart: int }

    [<CLIMutable>]
    type GraphEventsResponse =
        { value: GraphEvent[]
          // Option so an absent nextLink (the common single-page case)
          // deserialises to None rather than risking a missing-field error.
          [<JsonPropertyName("@odata.nextLink")>] nextLink: string option }

    let jsonOpts =
        let o = JsonSerializerOptions(PropertyNameCaseInsensitive = true)
        // The CLIMutable DTOs deserialise via System.Text.Json's default
        // object handler; OptionJsonConverter maps a present value to Some and
        // null to None. An absent property (e.g. the common single-page case
        // with no @odata.nextLink) simply stays at its default, which for an
        // option is null = None.
        o.Converters.Add(OptionJsonConverter())
        o

    /// Parse Graph's ISO-ish date string + IANA zone back into a UTC
    /// `DateTimeOffset`. We request timezone=UTC via the Prefer header so in
    /// practice the value is already Z — the zone handling here is a
    /// defence against Graph returning a different zone anyway.
    let parseGraphDateTime (dt: GraphDateTimeTz) : DateTimeOffset =
        if isNull (box dt) || isNull dt.dateTime then DateTimeOffset.MinValue
        else
            let parsed =
                DateTime.Parse(
                    dt.dateTime,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
                )
            DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Utc))

    let private opt (s: string) =
        if String.IsNullOrWhiteSpace s then None else Some s

    let toDomain (e: GraphEvent) : Meeting =
        { Id = MeetingId e.id
          Subject = (if isNull e.subject then "(no subject)" else e.subject)
          Start = parseGraphDateTime e.start
          End = parseGraphDateTime e.``end``
          Location =
              if isNull (box e.location) then None
              else opt e.location.displayName
          JoinUrl =
              if isNull (box e.onlineMeeting) then None
              else opt e.onlineMeeting.joinUrl
          IsCancelled = e.isCancelled
          IsReminderOn = e.isReminderOn
          ReminderMinutesBeforeStart = e.reminderMinutesBeforeStart }

    /// Deserialise one calendarView page into domain meetings plus the
    /// `@odata.nextLink` (if any) so the caller can follow pagination.
    let parsePage (body: string) : Meeting list * string option =
        let parsed = JsonSerializer.Deserialize<GraphEventsResponse>(body, jsonOpts)
        if isNull (box parsed) then [], None
        else
            let meetings =
                if isNull parsed.value then []
                else parsed.value |> Array.map toDomain |> Array.toList
            let next =
                match parsed.nextLink with
                | Some s when not (String.IsNullOrWhiteSpace s) -> Some s
                | _ -> None
            meetings, next

    /// Build the first calendarView URL. Graph expects round-trip ISO
    /// datetimes without offsets when combined with
    /// Prefer: outlook.timezone="UTC".
    let buildUrl (startT: DateTimeOffset) (endT: DateTimeOffset) =
        let fmt (d: DateTimeOffset) =
            d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        $"https://graph.microsoft.com/v1.0/me/calendarView"
        + $"?startDateTime={fmt startT}&endDateTime={fmt endT}"
        + "&$select=id,subject,start,end,location,onlineMeeting,isCancelled"
        + ",isReminderOn,reminderMinutesBeforeStart"
        + "&$orderby=start/dateTime"
        + "&$top=50"

    // ----- Mail: /me/messages

    [<CLIMutable>]
    type GraphEmailAddress =
        { name: string
          address: string }

    [<CLIMutable>]
    type GraphRecipient =
        { emailAddress: GraphEmailAddress }

    [<CLIMutable>]
    type GraphMessage =
        { id: string
          subject: string
          from: GraphRecipient
          toRecipients: GraphRecipient[]
          ccRecipients: GraphRecipient[]
          receivedDateTime: string
          internetMessageId: string
          bodyPreview: string
          webLink: string
          parentFolderId: string }

    [<CLIMutable>]
    type GraphMessagesResponse =
        { value: GraphMessage[]
          [<JsonPropertyName("@odata.nextLink")>] nextLink: string option }

    /// Graph message timestamps are ISO-8601 UTC ("...Z").
    let parseGraphTimestamp (s: string) : DateTimeOffset =
        match DateTimeOffset.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal) with
        | true, v -> v
        | _ -> DateTimeOffset.MinValue

    /// The display names and addresses carried by a recipient array, dropping
    /// blanks, so a rule's RecipientContains can match either.
    let private recipientStrings (rs: GraphRecipient[]) : string list =
        if isNull rs then []
        else
            rs
            |> Array.filter (fun r -> not (isNull (box r)) && not (isNull (box r.emailAddress)))
            |> Array.collect (fun r -> [| r.emailAddress.name; r.emailAddress.address |])
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.toList

    let messageToDomain (m: GraphMessage) : Email =
        let addr =
            if isNull (box m.from) || isNull (box m.from.emailAddress) then None
            else Some m.from.emailAddress
        let orEmpty (s: string) = if isNull s then "" else s
        // The RFC 5322 Message-ID is immutable: it stays the same when the
        // message is moved between folders, so it de-duplicates reminders
        // without the Graph store id, whose immutable-id variant breaks the
        // webLink. Fall back to the store id on the rare message that lacks one.
        let stableId =
            if String.IsNullOrWhiteSpace m.internetMessageId then m.id
            else m.internetMessageId
        let recipients = recipientStrings m.toRecipients @ recipientStrings m.ccRecipients
        { Id = EmailId stableId
          Subject = (if String.IsNullOrWhiteSpace m.subject then "(no subject)" else m.subject)
          FromName = addr |> Option.map (fun a -> orEmpty a.name) |> Option.defaultValue ""
          FromAddress = addr |> Option.map (fun a -> orEmpty a.address) |> Option.defaultValue ""
          Recipients = recipients
          Preview = orEmpty m.bodyPreview
          Received = parseGraphTimestamp m.receivedDateTime
          // Resolved here while the recipients are known, so the saved store
          // keeps the pull request link without having to keep recipients.
          WebLink = EmailLink.pullRequestUrl m.subject recipients |> Option.orElse (opt m.webLink) }

    /// Deserialise one messages page into (parentFolderId, Email) pairs plus
    /// the nextLink. The folder id rides along unused now that queries are
    /// scoped to a single folder, kept only to avoid reshaping the parser.
    let parseMessagesPage (body: string) : (string * Email) list * string option =
        let parsed = JsonSerializer.Deserialize<GraphMessagesResponse>(body, jsonOpts)
        if isNull (box parsed) then [], None
        else
            let emails =
                if isNull parsed.value then []
                else
                    parsed.value
                    |> Array.filter (fun m -> not (isNull (box m)) && not (String.IsNullOrEmpty m.id))
                    |> Array.map (fun m ->
                        (if isNull m.parentFolderId then "" else m.parentFolderId), messageToDomain m)
                    |> Array.toList
            let next =
                match parsed.nextLink with
                | Some s when not (String.IsNullOrWhiteSpace s) -> Some s
                | _ -> None
            emails, next

    /// First messages URL for a single folder: everything received since
    /// `since`, OLDEST first, so if paging is cut short it's the newest mail
    /// that's left for the next poll rather than older mail being skipped.
    /// `folderId` is a folder id or a well-known name such as "inbox".
    let buildMessagesUrl (folderId: string) (since: DateTimeOffset) =
        let ts =
            since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        let filter = Uri.EscapeDataString $"receivedDateTime ge {ts} and isDraft eq false"
        $"https://graph.microsoft.com/v1.0/me/mailFolders/{Uri.EscapeDataString folderId}/messages"
        + $"?$filter={filter}"
        + "&$select=id,subject,from,toRecipients,ccRecipients,receivedDateTime,internetMessageId,bodyPreview,webLink,parentFolderId"
        + "&$orderby=receivedDateTime asc"
        + "&$top=50"

    [<CLIMutable>]
    type GraphMailFolder =
        { id: string
          displayName: string
          parentFolderId: string
          childFolderCount: int }

    [<CLIMutable>]
    type GraphMailFoldersResponse =
        { value: GraphMailFolder[]
          [<JsonPropertyName("@odata.nextLink")>] nextLink: string option }

    let private folderSelect = "$select=id,displayName,parentFolderId,childFolderCount&$top=100"

    /// Top-level mail folders.
    let buildFoldersUrl () =
        $"https://graph.microsoft.com/v1.0/me/mailFolders?{folderSelect}"

    let buildChildFoldersUrl (folderId: string) =
        $"https://graph.microsoft.com/v1.0/me/mailFolders/{Uri.EscapeDataString folderId}/childFolders?{folderSelect}"

    /// One page of folders, each with its child-folder count (so the caller
    /// knows which to descend into), plus the nextLink.
    let parseFoldersPage (body: string) : (MailFolder * int) list * string option =
        let parsed = JsonSerializer.Deserialize<GraphMailFoldersResponse>(body, jsonOpts)
        if isNull (box parsed) then [], None
        else
            let orEmpty (s: string) = if isNull s then "" else s
            let folders =
                if isNull parsed.value then []
                else
                    parsed.value
                    |> Array.filter (fun f -> not (isNull (box f)) && not (String.IsNullOrEmpty f.id))
                    |> Array.map (fun f ->
                        { FolderId = f.id
                          DisplayName = orEmpty f.displayName
                          ParentFolderId = orEmpty f.parentFolderId },
                        f.childFolderCount)
                    |> Array.toList
            let next =
                match parsed.nextLink with
                | Some s when not (String.IsNullOrWhiteSpace s) -> Some s
                | _ -> None
            folders, next
