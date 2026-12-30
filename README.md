# meeting-notifier

A Windows tray app (F#, .NET 8) that polls Microsoft Graph for upcoming
calendar events and fires **aggressive, hard-to-miss** alerts when a meeting
is imminent. Designed for people who keep missing Teams/Outlook meetings
because toasts get buried and audio plays to headphones they aren't wearing.

Reminders follow each meeting's own Outlook reminder setting: a meeting with
its reminder switched off (e.g. a "Focus time" block) stays silent, while a
meeting with a reminder on alerts at its own lead time and again 2 minutes
before start. When an alert fires, the app surfaces it hard-to-miss:

1. An aggregating **Reminders window** (Outlook-styled) listing every active
   meeting, with per-row Join (Teams) / Chat / Snooze / Dismiss actions. Closing it
   only minimizes it; the next reminder pops it back to the front.
2. **Taskbar flashing** — `FlashWindowEx` with `FLASHW_TRAY |
   FLASHW_TIMERNOFG`; flashing continues until you click the window.
3. **Audio chime** routed to a *non-headphone* render device picked via
   NAudio (so speakers get it even if headphones are the default output). You
   can choose to chime on the final 2-minute reminder only.

It can also surface **email reminders**: incoming mail that matches your
rules (e.g. GitHub "review requested" emails) shows up in the same window as
a to-do you check off, with a small, soft ding instead of the meeting chime.
See [Email reminders](#email-reminders).

## Requirements

- Windows 10 1809+ / Windows 11
- .NET 8 SDK (for building) or the published runtime binary
- A Microsoft 365 tenant where you can register (or have IT register) a
  public-client app with:
  - **Delegated** `Calendars.Read` permission (admin-consented if the tenant
    requires it)
  - **Delegated** `Mail.Read` too, *only* if you use email reminders
  - Redirect URI `http://localhost` (mobile and desktop applications)

## First-run setup

The first time you launch Outlook Notifier (or any time `clientId`/`tenantId`
are missing), a small setup dialog asks for the **Application (client) ID**
and **Directory (tenant) ID** of a Microsoft Entra app registration — no JSON
editing required. Click **Save** and the app continues straight into
sign-in.

### Joining a team that already has a registration

If a teammate already set one up, you don't need your own. Ask them for its
**client ID** and **tenant** (the tenant can be your organisation's domain,
such as `contoso.com`), enter both in the dialog and sign in when the browser
opens. The IDs are stored only in your own config, never in this repo.

For sign-in to work without an admin approval prompt, the registration's
permissions should show *Granted for* your organisation in the Azure portal
under *API permissions*.

### Creating your own registration

To set one up, register a public-client app in the
[Azure portal](https://portal.azure.com) → *App registrations* → *New
registration*:

- **Supported account types:** accounts in your organizational directory.
- **Redirect URI:** *Mobile and desktop applications* → `http://localhost`.
- **API permissions:** *Microsoft Graph* → *Delegated* → `Calendars.Read`
  (admin-consented if your tenant requires it). Add `Mail.Read` as well if
  you want email reminders.

Copy the **Application (client) ID** and **Directory (tenant) ID** from the
app's Overview page into the dialog. (`tenantId` also accepts a domain such
as `contoso.onmicrosoft.com`.)

## Configuration

Config lives at `%APPDATA%\OutlookNotifier\config.json`. The first-run dialog
writes `clientId` / `tenantId` for you; the remaining settings are edited in
this file directly:

```json
{
  "clientId": "00000000-0000-0000-0000-000000000000",
  "tenantId": "contoso.onmicrosoft.com",
  "finalReminderMinutes": 2,
  "audioDeviceName": "",
  "pollIntervalSeconds": 60,
  "soundOnFinalOnly": false,
  "emailRules": [],
  "emailLookbackHours": 24,
  "emailIncludedFolders": [],
  "keepFinishedPullRequests": false
}
```

Reminders follow each meeting's own Outlook reminder setting. A meeting with
its reminder switched off (e.g. a "Focus time" block) raises no alert. A
meeting with a reminder on alerts at its own lead time (the *initial*
reminder) and again `finalReminderMinutes` before start (the always-on
*final* reminder); the two are de-duplicated.

- `finalReminderMinutes` — minutes before start for the always-on final
  reminder, which pops the window to the front, flashes, and chimes
  (default: 2). Non-positive values fall back to the default.
- `soundOnFinalOnly` — when `true`, only the final reminder chimes; earlier
  reminders show silently (default: `false`). Also toggleable from the tray
  menu ("Only chime on final reminder").
- `audioDeviceName` — exact friendly name of the render device to play the
  chime through (e.g. `"Speakers (Realtek(R) Audio)"`). Leave empty to let
  the app auto-pick the first active non-headphone device.
- `pollIntervalSeconds` — Graph calendarView poll cadence. It is
  automatically capped so it's never slower than the final-reminder window
  (e.g. a 2-minute final reminder forces a poll of at most 120s), otherwise a
  tick could step over the window and miss the alert.

## Email reminders

Add rules to `emailRules` and any new email that matches one appears in the
Reminders window as a row you have to tick off — handy for pull requests
and other things where someone is waiting on you:

```json
"emailRules": [
  { "name": "PR reviews", "from": "notifications@github.com", "recipientContains": "review_requested@noreply.github.com",
    "bodyContains": "requested your review on, requested review from" },
  { "name": "Deploy approvals", "recipientContains": "approval_requested@noreply.github.com" },
  { "name": "Azure DevOps", "from": "azuredevops@microsoft.com" },
  { "name": "My team's PRs", "from": "Tom Dullemond, Adam Grande", "subjectExcludesPrefix": "Re:, Fwd:" },
  { "subjectContains": "action required" }
]
```

- `from` — partial, case-insensitive match against the sender's address
  *or* display name (`"github.com"` is enough).
- `recipientContains` — partial, case-insensitive match against the **To**
  and **Cc** recipients (address or display name). GitHub notifications all
  come *from* `notifications@github.com`, but carry their reason as a Cc
  address — e.g. a deployment-approval request Cc's
  `approval_requested@noreply.github.com`, a review request
  `review_requested@noreply.github.com` — so this is how you single those
  out. (GitHub's reason addresses never appear in `from`.)
- `subjectContains` — partial, case-insensitive match against the subject.
- `bodyContains` — partial, case-insensitive match against the start of the
  body (about the first 255 characters). Use this for GitHub review
  requests: GitHub threads every notification for a PR under one
  `Re: [repo] Title (PR #n)` subject and keeps `review_requested` in Cc on
  all of them, so only the body ("requested your review on", or "requested
  review from @org/team") separates a new request from later comments. Don't
  pair it with `subjectExcludesPrefix: "Re:"`, which drops them all.
- `from`, `recipientContains`, `subjectContains` and `bodyContains` each take a
  comma-separated list that matches when **any** one term hits — handy when
  two senders share an address but differ by name (both GitHub authors send
  from `notifications@github.com`).
- `subjectExcludesPrefix` — comma-separated prefixes (e.g. `"Re:, Fwd:"`)
  that skip the email when its subject **starts with** any of them, so
  replies and forwards don't surface. It only narrows a rule; a rule with
  nothing but an exclusion is ignored.
- When a rule sets more than one criterion, all set criteria must match. A
  rule with no matching criterion is ignored.
- `name` — optional label shown on the row; defaults to the criteria.
- `disabled` — set to `true` to park a rule without deleting it. A disabled
  rule raises no reminders but can still be dry-run.
- `emailLookbackHours` — every startup re-scans at least this many hours of
  mail (default: 24, max: 72), so anything that matched a rule before it
  existed is picked up. Already-surfaced mail never re-alerts.

The app keeps a cursor of the last mail it scanned and always resumes from
it, however long it was closed, so there are no gaps. A large backlog is
paged in over several polls rather than skipped.

**GitHub pull requests** get one row each, however many emails GitHub sends.
Your rules decide which email adds the row; after that, every email about the
same pull request updates it, whether or not it matches a rule:

- The row shows the pull request's name (up to two lines; hover for the rest),
  then its repository and number, then its status.
- A review request, to you or to a team, marks the row *Review requested* and
  alerts you. Other activity quietly adds to its update count.
- Once ticked off, the pull request stays away until review is requested again.
- A merged or closed pull request is removed. To keep it until you tick it off,
  turn off **Automatically remove merged and closed pull requests** in Settings →
  Email reminders (`keepFinishedPullRequests: true`).
- Status is read from the emails in scanned folders, so anything GitHub doesn't
  email you about won't show.

**Debugging rules:** in Settings → Email reminders, **Test** on a rule (or
**Test enabled rules**) dry-runs it over the last N hours of mail and lists
every match without raising reminders. Each match shows whether it is
pending, checked off, *grouped* into its pull request, *missed* (the live app scanned past it without
surfacing it), not polled yet, or *rule not live* (the rule is off or was
changed since startup). Only scanned folders are searched, so if an email
you expected doesn't appear at all, it's in a folder that isn't scanned.

For a fuller picture, run the app from a terminal with `--diagnose`. It signs
in silently with the cached account (run the app normally once first), raises
no reminders, and prints the folder tree with the scanned folders marked,
then every email in the window with its sender, To/Cc, body preview and, for
each rule, which criteria passed (`+`) or failed (`-`). Pass a number of
hours (default 24) and optionally `--rules file.json` (an `emailRules`-shaped
array) to try rules without touching your config. The report is also saved to
`%LOCALAPPDATA%\OutlookNotifier\diagnose.txt` (local, not roaming, since it
holds mail content; it's overwritten on each run).

```powershell
# The installed exe lives under %LOCALAPPDATA%\<install folder>\current
& (Get-Process OutlookNotifier).Path --diagnose 72 --rules .\rules.json | Out-Host
```

- `emailIncludedFolders` — extra folders to scan in addition to the Inbox,
  by display name (case-insensitive), e.g. `["Archive", "Newsletters"]`. A
  sub-folder is only scanned when it's named here in its own right.

Only your **Inbox** is scanned by default, which keeps Sent, Drafts, Deleted
and Junk mail from ever raising a reminder. Add folders to
`emailIncludedFolders` to scan them too; that list is resolved to folder ids
hourly, and if it can't be read, that poll is skipped rather than guess. Each
email that adds a row alerts once:

- A soft single-note ding plays (if **Play sound** is on) — not the big
  meeting chime — and the window appears and flashes without stealing focus.
- **Open** (↗) opens the email in Outlook on the web, or the pull request on
  GitHub; the row stays.
- **Done** (✓) checks it off and removes the row.
- **Snooze all** / the title-bar X only snooze meetings; email rows stay,
  so the window minimises to the taskbar until you tick them off.
  **Dismiss all** clears everything, emails included.

Email reminders survive restarts. `%APPDATA%\OutlookNotifier\email-reminders.json`
holds the ones still waiting (shown again, silently, on launch), the ones
you've ticked off (never shown again; forgotten after 30 days) and the
polling cursor, so mail that arrives while the app is closed is picked up
next launch (catching up at most 3 days).

The Reminders window groups rows into **Meetings** (soonest first) and
**Emails** (newest first). Each section grows to 5 rows and then scrolls on
its own; an empty section is hidden, and **Snooze all** only appears when
there are meetings.

Email reminders need the `Mail.Read` permission on your app registration.
When rules are configured it's consented in the **same sign-in prompt** as
the calendar (or in one prompt the first time, if you'd already signed in
before adding rules). Tokens are still requested separately, so a missing
mail consent never stops meeting alerts: if the combined prompt fails (e.g.
your tenant needs an admin to approve `Mail.Read`), the app falls back to a
calendar-only sign-in, the tray indicator shows **Not connected** with an
`Email:` reason, and it won't keep prompting. Use **Reconnect to Microsoft 365...** to try again.

Configuration is read once at launch, so **edits only take effect after you
restart Outlook Notifier**. The Settings menu item reminds you of this when
it opens the file.

## Build and run

```powershell
dotnet build OutlookNotifier.sln -c Release
dotnet run --project src/OutlookNotifier
```

First launch opens the system browser for delegated OAuth sign-in. The
MSAL token cache at `%APPDATA%\OutlookNotifier\msal.cache` persists the
refresh token (DPAPI-protected), so subsequent launches are silent.

## Install & auto-update

Released builds are packaged with [Velopack](https://velopack.io/). Grab
`OutlookNotifier-win-Setup.exe` from the
[Releases](https://github.com/daniellittledev/meeting-notifier/releases) page
and run it — it's a per-user install (no admin prompt) and registers the
Start-Menu shortcut needed for toasts.

The app checks GitHub Releases for a newer version on startup and downloads
it in the background; when one is ready the tray menu shows **Restart to
apply update**. You can also trigger a check manually via **Check for
updates…**. Updates are skipped automatically when running an uninstalled
build (e.g. `dotnet run`).

## Releasing

Releases are cut by pushing a `vX.Y.Z` tag; the `release.yml` workflow
publishes a self-contained `win-x64` build, packs it with Velopack, and
uploads the installer + delta packages to a GitHub Release:

```powershell
git tag v1.0.0
git push origin v1.0.0
```

## Tray menu

Right-click the tray icon for the menu. The top item is a **connection
indicator** showing whether the background poll is reaching Microsoft Graph:

- 🟢 **Connected** — the last poll succeeded and meetings are being tracked.
- 🟡 **Connecting...** — startup, or a poll is in flight (no result yet).
- 🔴 **Not connected** — the last poll failed; hover the item for the reason.

The tray-icon tooltip mirrors the same state, and clicking the indicator
forces an immediate poll instead of waiting for the next tick.

## Run at startup

Right-click the tray icon → **Run at startup** (toggle). This writes
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\OutlookNotifier`
pointing at the current executable.

## Tests

Pure alert-engine logic is fully unit-tested:

```powershell
dotnet test tests/OutlookNotifier.Tests
```

## Replacing the chime

`src/OutlookNotifier/alert.wav` is a placeholder two-tone chime (and
`email.wav` the softer email ding). Replace
it with anything louder/more distinctive — it's embedded as a resource at
build time, so just drop in a new `alert.wav` and rebuild.

## Architecture at a glance

```
Program.fs          entry point, wiring
  └─ TrayApp.fs           NotifyIcon + polling loop + UI marshalling
       ├─ Config.fs            %APPDATA%\...\config.json load/save
       ├─ Auth.fs              MSAL public client + persistent cache
       ├─ GraphParsing.fs      PURE: Graph JSON → domain Meeting (+ paging)
       ├─ GraphClient.fs       ICalendarSource/IMailSource + Graph implementations
       ├─ AlertEngine.fs       PURE: which alerts fire this tick
       ├─ GitHubMail.fs        PURE: recognises GitHub pull request emails
       ├─ EmailRules.fs        PURE: email rule matching + polling cursor
       ├─ Notifications.fs     Toast + FlashWindowEx + NAudio
       ├─ AumidRegistration.fs Start-Menu .lnk with AUMID for toasts
       ├─ Startup.fs           HKCU Run key toggle
       ├─ Updater.fs           Velopack self-update against GitHub Releases
       ├─ Fluent.fs            Windows 11 theme shared by Settings and setup
       └─ SetupWindow.fs       First-run window for clientId/tenantId
  └─ Domain.fs              shared records and DUs
```

`ICalendarSource` is the seam for a future ICS/Exchange source — swap the
implementation without touching AlertEngine or TrayApp.

## Why a Start-Menu shortcut appears on first run

Unpackaged Win32 apps can't send Windows toast notifications without an
AUMID registered in a Start-Menu `.lnk`. `AumidRegistration.ensure` writes
`%AppData%\Microsoft\Windows\Start Menu\Programs\OutlookNotifier.lnk` on
first run. Delete it and the shortcut will be rewritten on the next launch.
