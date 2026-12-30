# GitHub reminders: one row per pull request

## Why

GitHub sends many emails about one pull request, and how many depends on each person's notification settings. Today every matching email becomes its own row, so one thing to do can look like ten. The main case is being asked for a review, then being asked again.

## Goals

- A pull request has at most one row, however many emails arrive.
- The row shows whether your review was requested and how many updates have arrived since.
- A ticked-off pull request stays away until your review is requested again.
- You choose whether merged and closed pull requests clear themselves or wait to be ticked off.
- GitHub reminders show the GitHub icon instead of the mail icon.

## Non-goals

- Calling the GitHub API or signing in to GitHub.
- Grouping issues, Actions runs or other GitHub mail. They get the icon and otherwise behave as they do now.
- Settings beyond the one for merged and closed pull requests.

## Approaches

1. **Group by PR (chosen).** Rules still decide which mail creates a row, and all mail about the same PR folds into it. Broad rules still give a row for each watched PR.
2. **Review requests only.** Built in, with no rule needed. Shortest list, but gives no way to follow new PRs.
3. **GitHub API.** Always accurate, but needs a GitHub sign-in and is a much larger change.

## Behaviour

A PR email comes from `notifications@github.com` with a subject ending in `(PR #n)`. The PR is identified by repository and number, ignoring case and `Re:`.

| Email | No row yet | Row listed | Ticked off |
|---|---|---|---|
| Your review requested | Add the row if a rule matches | Set "Review requested", reset the count, chime | Bring the row back, chime |
| Merged or closed | Nothing | Remove the row, or mark it (see Setting) | Nothing |
| Anything else | Add the row if a rule matches | Add one to the count, silently | Nothing |

- Once a PR has been listed, later emails about it don't need to match a rule. Otherwise a rule for "requested your review" would hide every update, and "skip `Re:`" would hide a re-request.
- A later comment never replaces the "Review requested" status.
- A request to you ("requested your review on") or to a team ("requested review from @org/team on") counts. A request to another named person doesn't. GitHub doesn't say in the email whether you are in that team, but it normally only emails the team's members and people watching the repository.
- A re-request only brings a row back if it is newer than the last email the ticked-off row had included.
- A row removed by a merge or close counts as ticked off, so a review request after a reopen brings it back.
- Updates don't chime, open or flash the window, or move the row. Its time is that of the latest request, or of the first email when there was none.

```
[GitHub]  Fix login timeout
          acme/web #123
          5 mins ago · Review requested · 4 updates · Tom · PR reviews
```

The name wraps to at most two lines, with the full name in its tooltip. The count is left out at zero. Every PR row opens the pull request.

## Setting

Settings → Email reminders gets a toggle, **Automatically remove merged and closed pull requests**, on by default.

- **On:** the row is removed when the merged or closed email arrives.
- **Off:** the row stays, its status changes to "Merged" or "Closed", and it waits to be ticked off. This is silent, like any other update. A later review request sets it back to "Review requested".
- Changing the toggle affects emails handled from then on. Rows already marked stay until ticked off.
- It is saved as `keepFinishedPullRequests`, off by default. A missing true/false setting loads as false, so existing users get automatic removal without a migration.

## Constraints

- State survives restarts. Every startup re-scans recent mail, so each email must count only once.
- Existing `email-reminders.json` files still load, and duplicate PR rows already saved are merged.
- Ticked-off PRs are kept for the existing 30-day retention, measured from when they were ticked off or their latest email since, whichever is later.
- The rule tester reports a folded email as handled, not as missed.
- Status comes from the subject and the first 255 or so characters of mail in scanned folders. An unrecognised email counts as an update.
- Wording confirmed against real emails: "Merged #13 into main." and "Closed #4916." at the start of the body. If GitHub changes it, the row stays with one more update, whatever the setting.

## Left to the builder

- Keep PR recognition and folding pure and test them first, including re-scans, out-of-order mail and old saved files.
- Draw the GitHub mark as a vector in the row's theme colour.
- Update the email reminders section of the README.
