module OutlookNotifier.Tests.ConfigTests

open Xunit
open FsUnit.Xunit
open OutlookNotifier

let private baseCfg : Config.AppConfig =
    { ClientId = "cid"
      TenantId = "tid"
      FinalReminderMinutes = 2
      AudioDeviceName = "Speakers"
      PollIntervalSeconds = 60
      KeepOnTop = true
      SoundEnabled = true
      SoundOnFinalOnly = false
      Volume = 70
      EmailRules = [||]
      EmailLookbackHours = 24
      EmailIncludedFolders = [||]
      KeepFinishedPullRequests = false
      TrayClickOpensSettings = true
      EmailSoundEnabled = false
      EmailVolume = 50 }

[<Fact>]
let ``sanitize defaults a non-positive final reminder`` () =
    let cfg = { baseCfg with FinalReminderMinutes = 0 }
    (Config.sanitize cfg).FinalReminderMinutes |> should equal 2

[<Fact>]
let ``sanitize keeps a positive final reminder`` () =
    let cfg = { baseCfg with FinalReminderMinutes = 5 }
    (Config.sanitize cfg).FinalReminderMinutes |> should equal 5

[<Fact>]
let ``sanitize clamps poll interval to the final-reminder window`` () =
    // Final reminder is 2 min => a 120s window; a 300s poll would step clean
    // over it and never fire, so it must be clamped down.
    let cfg =
        { baseCfg with
            FinalReminderMinutes = 2
            PollIntervalSeconds = 300 }
    (Config.sanitize cfg).PollIntervalSeconds |> should equal 120

[<Fact>]
let ``sanitize keeps a poll interval already within the window`` () =
    let cfg =
        { baseCfg with
            FinalReminderMinutes = 2
            PollIntervalSeconds = 45 }
    (Config.sanitize cfg).PollIntervalSeconds |> should equal 45

[<Fact>]
let ``sanitize replaces a non-positive poll interval with the default`` () =
    // Default poll is 60; the window from a 10-min final reminder is 600s, so
    // 60 stands.
    let cfg =
        { baseCfg with
            FinalReminderMinutes = 10
            PollIntervalSeconds = 0 }
    (Config.sanitize cfg).PollIntervalSeconds |> should equal 60

[<Fact>]
let ``sanitize clamps an over-range volume down to 100`` () =
    let cfg = { baseCfg with Volume = 150 }
    (Config.sanitize cfg).Volume |> should equal 100

[<Fact>]
let ``sanitize clamps a negative volume up to 0`` () =
    let cfg = { baseCfg with Volume = -5 }
    (Config.sanitize cfg).Volume |> should equal 0

[<Fact>]
let ``sanitize leaves an in-range volume unchanged`` () =
    let cfg = { baseCfg with Volume = 40 }
    (Config.sanitize cfg).Volume |> should equal 40

[<Fact>]
let ``sanitize clamps the email volume to 100`` () =
    (Config.sanitize { baseCfg with EmailVolume = 150 }).EmailVolume |> should equal 100
    (Config.sanitize { baseCfg with EmailVolume = 30 }).EmailVolume |> should equal 30

[<Fact>]
let ``sanitize defaults a missing or non-positive email volume`` () =
    // A config written before EmailVolume existed loads it as 0.
    (Config.sanitize { baseCfg with EmailVolume = 0 }).EmailVolume |> should equal 50
    (Config.sanitize { baseCfg with EmailVolume = -5 }).EmailVolume |> should equal 50

[<Fact>]
let ``sanitize replaces null strings with empty`` () =
    let cfg =
        { baseCfg with
            ClientId = null
            TenantId = null
            AudioDeviceName = null }
    let s = Config.sanitize cfg
    s.ClientId |> should equal ""
    s.TenantId |> should equal ""
    s.AudioDeviceName |> should equal ""

[<Fact>]
let ``sanitize replaces null email rules with an empty array`` () =
    let cfg = { baseCfg with EmailRules = null }
    (Config.sanitize cfg).EmailRules |> should equal ([||] : Config.EmailRule[])

[<Fact>]
let ``sanitize replaces null rule fields with empty strings`` () =
    let rule : Config.EmailRule =
        { Name = null; From = "github.com"; RecipientContains = null; SubjectContains = null; BodyContains = null
          SubjectExcludesPrefix = null; Disabled = false }
    let cfg = { baseCfg with EmailRules = [| rule |] }
    let r = (Config.sanitize cfg).EmailRules.[0]
    r.Name |> should equal ""
    r.From |> should equal "github.com"
    r.RecipientContains |> should equal ""
    r.SubjectContains |> should equal ""
    r.BodyContains |> should equal ""
    r.SubjectExcludesPrefix |> should equal ""

[<Fact>]
let ``parseRules reads a rules array and cleans it up`` () =
    let rules =
        Config.parseRules """[ { "name": "Reviews", "from": "notifications@github.com", "bodyContains": "requested your review on" } ]"""
    rules |> Result.map (Array.map (fun r -> r.Name, r.BodyContains, r.SubjectContains, r.Disabled))
    |> should equal (Ok [| "Reviews", "requested your review on", "", false |] : Result<_, string>)

[<Fact>]
let ``parseRules rejects a whole config object instead of throwing`` () =
    Config.parseRules """{ "emailRules": [] }""" |> Result.isError |> should be True
    Config.parseRules "null" |> Result.isError |> should be True

[<Fact>]
let ``sanitize defaults a missing email lookback`` () =
    let cfg = { baseCfg with EmailLookbackHours = 0 }
    (Config.sanitize cfg).EmailLookbackHours |> should equal 24

[<Fact>]
let ``sanitize caps the email lookback`` () =
    let cfg = { baseCfg with EmailLookbackHours = 1000 }
    (Config.sanitize cfg).EmailLookbackHours |> should equal Config.maxEmailLookbackHours

[<Fact>]
let ``sanitize trims included folders and drops blanks`` () =
    let cfg = { baseCfg with EmailIncludedFolders = [| " Archive "; ""; null; "News" |] }
    (Config.sanitize cfg).EmailIncludedFolders |> should equal [| "Archive"; "News" |]

[<Fact>]
let ``sanitize replaces null included folders`` () =
    let cfg = { baseCfg with EmailIncludedFolders = null }
    (Config.sanitize cfg).EmailIncludedFolders |> should equal ([||] : string[])

[<Theory>]
[<InlineData("11111111-2222-3333-4444-555555555555")>]
[<InlineData("  11111111-2222-3333-4444-555555555555 ")>]
let ``isClientId accepts a GUID`` (value: string) =
    Config.isClientId value |> should equal true

[<Theory>]
[<InlineData("")>]
[<InlineData("eventsair.com")>]
[<InlineData("11111111-2222-3333-4444")>]
let ``isClientId rejects anything that isn't a GUID`` (value: string) =
    Config.isClientId value |> should equal false

[<Fact>]
let ``isClientId rejects null`` () =
    Config.isClientId null |> should equal false

[<Fact>]
let ``a config saved before the setting existed removes finished pull requests`` () =
    let cfg = System.Text.Json.JsonSerializer.Deserialize<Config.AppConfig> """{ "ClientId": "cid" }"""
    (Config.sanitize cfg).KeepFinishedPullRequests |> should be False
