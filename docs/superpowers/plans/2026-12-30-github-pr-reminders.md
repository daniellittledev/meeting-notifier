# GitHub PR Reminders Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Show one live reminder row per GitHub pull request, however many emails GitHub sends.

**Architecture:** A pure `GitHubMail` module recognises PR emails and what happened. `EmailStore.receive` folds each poll's new mail into the saved rows and reports which rows to alert, update or remove. The tray app and window only apply those changes.

**Tech Stack:** F# / .NET 8, WPF, xUnit + FsUnit.

**Spec:** `docs/superpowers/specs/2026-12-30-github-pr-reminders-design.md`

## Global Constraints

- Only mail from `notifications@github.com` with a subject ending `(PR #n)` is grouped. Identity is repository + number, ignoring case and `Re:`.
- Updates never chime, open or flash the window, or move the row.
- Existing `email-reminders.json` and `config.json` files keep loading.
- Test command: `dotnet test tests/OutlookNotifier.Tests`. Leave changes uncommitted until the user asks.

## Review Focus

- The same mail re-fetched after a restart: counts and alerts don't change (Task 2).
- Mail arriving out of order, such as an older merge after a newer request: the row survives (Task 2).
- A PR requested and merged within one poll: no row and no chime (Task 2).
- A row ticked off while a poll is folding mail into it: the row doesn't reappear (Task 3).
- A comment that quotes "Merged #7 into main." partway through: only an update (Task 1).

### Task 1: Recognise GitHub mail

**Files:** Create `src/OutlookNotifier/GitHubMail.fs` (compiled after `Domain.fs` in both projects), `tests/OutlookNotifier.Tests/GitHubMailTests.fs`. Modify `Domain.fs`, `EmailLink.fs`, `GraphParsing.fs`, `ReminderWindow.fs` and their tests.

**Interfaces (produces):**
- Domain: `PullRequestId = { Repo: string; Number: int }`, `PullRequestStatus = Active | ReviewRequested | Merged | Closed`, `PullRequestActivity = { PullRequest: PullRequestId; Status: PullRequestStatus; Updates: int; Latest: DateTimeOffset }`, and `EmailAlert.Activity: PullRequestActivity option`
- `GitHubMail.isGitHub: fromAddress: string -> bool`
- `GitHubMail.pullRequestOf: fromAddress: string -> subject: string -> PullRequestId option`
- `GitHubMail.statusOf: PullRequestId -> preview: string -> PullRequestStatus` (`Active` for anything unrecognised)
- `GitHubMail.pullRequestUrl: fromAddress: string -> subject: string -> string option`, `isPullRequestUrl: string -> bool`, `title: string -> string` (drops `Re:`)

- [ ] Write failing tests for your and team requests, another person's request, merged, closed, another PR's number, a quoted merge, `Re:` and case, and a non-GitHub sender
- [ ] Implement, replacing `EmailLink.pullRequestUrl` and `EmailLink.isPullRequest`, so every PR email links to its PR
- [ ] Run the tests: all pass

### Task 2: Fold mail into rows

**Files:** Modify `EmailRules.fs`, `EmailStore.fs` and their tests.

**Interfaces:**
- Consumes: Task 1.
- Produces: `EmailRules.Incoming = { Email: Email; RuleName: string option }`; `EmailRules.computeNew` returns `Incoming list * EmailState`; `SurfacedStatus.Grouped`
- `EmailStore.RowChange = Alerted of EmailId | Updated of EmailId | Removed of EmailId`
- `EmailStore.receive: keepFinished: bool -> Incoming list -> EmailStore -> RowChange list * EmailStore`
- `EmailStore` gains `Folded: Map<EmailId, DateTimeOffset>` and `DonePullRequests: Map<PullRequestId, DonePullRequest>`, where `DonePullRequest = { Included: DateTimeOffset; Latest: DateTimeOffset }`

A row keeps the id of its first email, so the window can replace it in place. Changes are reported once per row, from the state at the end of the batch.

- [ ] Write failing tests for every cell of the spec's behaviour table, both setting values, each Review Focus line above, pruning, JSON round-trip, and loading an old file with duplicate PR rows
- [ ] Implement and run the tests: all pass

### Task 3: Setting, row and wiring

**Files:** Modify `Config.fs`, `ReminderList.fs`, `ReminderWindow.fs`, `Notifications.fs`, `SettingsWindow.fs`, `TrayApp.fs`, `README.md`, `ConfigTests.fs`, `ReminderListTests.fs`.

**Interfaces:**
- Consumes: Tasks 1 and 2.
- Produces: `AppConfig.KeepFinishedPullRequests: bool`; `ReminderList.ReminderIcon = CalendarIcon | MailIcon | GitHubIcon` on `Reminder.Icon`; `ReminderWindow.UpdateEmail` and `RemoveEmail`

- [ ] Write failing tests: a missing setting loads as `false`; the PR subtitle reads `Review requested · 4 updates · Tom · PR reviews`; `1 update` is singular; zero is left out; GitHub mail gets `GitHubIcon`
- [ ] Implement. Each UI change re-reads the row from the store first, so a row ticked off meanwhile stays gone
- [ ] Add the toggle "Automatically remove merged and closed pull requests" to Settings → Email reminders
- [ ] Update the README, run the tests and build the app
- [ ] Check the rows and the toggle in the running UI
