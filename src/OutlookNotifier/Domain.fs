namespace OutlookNotifier

open System

/// Core domain types shared across the app. No I/O or framework references
/// live in here — keeping this module dependency-free lets AlertEngine stay
/// pure and unit-testable.
module Domain =

    type MeetingId = MeetingId of string

    type Meeting =
        { Id: MeetingId
          Subject: string
          Start: DateTimeOffset
          End: DateTimeOffset
          Location: string option
          JoinUrl: string option
          IsCancelled: bool
          /// Whether the meeting's own Outlook reminder is switched on. When
          /// off (e.g. a "Focus time" block) the meeting raises no alerts.
          IsReminderOn: bool
          /// The meeting's own reminder lead time in minutes, used as the
          /// initial alert threshold alongside the always-on final reminder.
          ReminderMinutesBeforeStart: int }

    /// Minutes-before-meeting at which an alert should fire.
    type AlertThreshold = AlertThreshold of minutesBefore: int

    /// Uniquely identifies one fired alert (same meeting at different
    /// thresholds counts as distinct alerts).
    type AlertKey = { Meeting: MeetingId; Threshold: AlertThreshold }

    /// Alert-engine state: which (meeting, threshold) pairs have already
    /// been fired, which meetings are snoozed until when, and which meetings
    /// the user has dismissed (so no further thresholds fire for them).
    type AlertState =
        { Fired: Set<AlertKey>
          Snoozed: Map<MeetingId, DateTimeOffset>
          Dismissed: Set<MeetingId> }

    module AlertState =
        let empty =
            { Fired = Set.empty
              Snoozed = Map.empty
              Dismissed = Set.empty }

    /// A single alert that needs to be delivered on this tick.
    type PendingAlert =
        { Meeting: Meeting
          Threshold: AlertThreshold }

    /// The user action taken on a toast notification. Snooze carries the
    /// absolute time to re-remind at (the button always targets a couple of
    /// minutes before the meeting start) rather than a duration, so it is
    /// immune to clock skew between the UI click and the next poll tick.
    type AlertAction =
        | Join of url: string
        | OpenChat of url: string
        | Snooze of until: DateTimeOffset
        | Dismiss

    // ----- Email reminders

    /// Graph message id. Requested as an immutable id so it survives the
    /// message being moved between folders.
    type EmailId = EmailId of string

    type Email =
        { Id: EmailId
          Subject: string
          FromName: string
          FromAddress: string
          /// The To and Cc recipients' display names and addresses, flattened
          /// for rule matching. GitHub carries its notification reason here —
          /// e.g. a deployment approval request cc's
          /// "approval_requested@noreply.github.com" — which the From never
          /// reveals. Empty for emails rebuilt from the saved store, where
          /// matching has already happened.
          Recipients: string list
          /// The start of the plain-text body (Graph's bodyPreview, ~255
          /// chars). GitHub states the actual event here ("requested your
          /// review on"), which subject and reason address can't tell apart
          /// from later comments on the same thread. Empty for emails rebuilt
          /// from the saved store.
          Preview: string
          Received: DateTimeOffset
          /// What the Open button opens: the email's Outlook web link, or for
          /// a GitHub pull request email the pull request itself.
          WebLink: string option }

    /// Identifies a GitHub pull request. `Repo` is "owner/name" in lower case.
    type PullRequestId = { Repo: string; Number: int }

    type PullRequestStatus =
        /// Open, with no review asked of you that we know of.
        | Active
        | ReviewRequested
        | Merged
        | Closed

    /// Where a pull request's reminder row stands, folded from its emails.
    type PullRequestActivity =
        { PullRequest: PullRequestId
          Status: PullRequestStatus
          /// Emails received since the row was added or review last requested.
          Updates: int
          /// Received time of the newest email folded into the row, or of the
          /// merge or close once finished.
          Latest: DateTimeOffset }

    /// An email that matched one of the configured rules and should be
    /// surfaced as a check-off reminder.
    type EmailAlert =
        { Email: Email
          /// Human-readable label of the rule that matched.
          RuleName: string
          /// Set when the row stands for a whole GitHub pull request.
          Activity: PullRequestActivity option }

    /// An email row as it was on screen. `Received` tells a row the user saw
    /// from one a newer review request has since changed.
    type ShownEmail = { Id: EmailId; Received: DateTimeOffset }

    /// The user action taken on email reminder rows. Opening keeps the row
    /// (it's a to-do until checked off); Done checks off one or more rows in
    /// one go (a single Done for "Dismiss all", so it's one store write).
    type EmailAction =
        | OpenEmail of url: string
        | Done of ShownEmail list

    /// A mailbox folder, used to resolve a configured folder display name to
    /// the id scanned for reminders.
    type MailFolder =
        { FolderId: string
          DisplayName: string
          ParentFolderId: string }

    /// One poll's worth of mail, oldest first. `Truncated` means a folder's
    /// fetch hit its page cap, so `NewestReceived` (the oldest truncation
    /// point across the scanned folders) is as far as the cursor may advance.
    type MailBatch =
        { Emails: Email list
          Truncated: bool
          NewestReceived: DateTimeOffset option }

    /// Everything the poller would see over one window, laid bare for the
    /// `--diagnose` command: the whole folder tree and each scanned folder's
    /// mail (folder id, then its emails and whether paging was cut short).
    type MailDiagnosis =
        { Folders: MailFolder list
          ScannedFolders: (string * Result<Email list * bool, string>) list }
