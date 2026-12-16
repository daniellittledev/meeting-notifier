namespace OutlookNotifier

open System
open System.Windows
open System.Windows.Controls

/// First-run window that collects the app registration's client and tenant
/// IDs, styled like Settings so setup is the same app from the first screen.
module SetupWindow =

    open Fluent

    let private clientIdFormat = "A GUID, e.g. 00000000-0000-0000-0000-000000000000"
    let private tenantFormat = "A GUID, or your organisation's domain, e.g. contoso.com"

    let private isBlank (s: string) = String.IsNullOrWhiteSpace s

    /// A label, its box, and a small line beneath it for format or error text.
    let private field (palette: Palette) (styles: ResourceDictionary) (label: string) (value: string) (hint: string) =
        let panel = StackPanel(Margin = Thickness(0.0, 0.0, 0.0, 12.0))
        let caption = text label 14.0 FontWeights.Normal palette.Text
        caption.Margin <- Thickness(0.0, 0.0, 0.0, 6.0)
        let box = input styles label value
        let hintText = text hint 12.0 FontWeights.Normal palette.Subtle
        hintText.Margin <- Thickness(2.0, 4.0, 2.0, 0.0)
        panel.Children.Add caption |> ignore
        panel.Children.Add box |> ignore
        panel.Children.Add hintText |> ignore
        panel, box, hintText

    /// Shows the window modally. Returns the trimmed (clientId, tenantId) on
    /// Save, or None if the user closed or cancelled it.
    let show (current: Config.AppConfig) : (string * string) option =
        let palette = currentPalette ()
        let styles = loadStyles ()
        let window =
            Window(
                Title = "Setup — Outlook Notifier",
                Width = 480.0,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen)
        applyTheme palette window
        window.Resources.MergedDictionaries.Add styles

        let heading = text "Connect to Microsoft 365" 20.0 FontWeights.SemiBold palette.Text
        heading.Margin <- Thickness(0.0, 0.0, 0.0, 8.0)
        let intro =
            registrationHelp palette (
                "Outlook Notifier reads your calendar and email from Microsoft 365. Enter the client and tenant IDs of "
                + "your Microsoft Entra app registration, or ask a teammate who has one. ")
        intro.FontSize <- 14.0
        intro.Margin <- Thickness(0.0, 0.0, 0.0, 20.0)

        let clientPanel, clientBox, clientHint =
            field palette styles "Application (client) ID" current.ClientId clientIdFormat
        let tenantPanel, tenantBox, _ =
            field palette styles "Directory (tenant) ID" current.TenantId tenantFormat

        let mutable result = None
        let buttons, save =
            dialogButtons styles "Save" (fun () ->
                result <- Some(clientBox.Text.Trim(), tenantBox.Text.Trim())
                window.DialogResult <- Nullable true)

        // The format line turns red once a non-GUID client ID has been typed,
        // and Save waits for a GUID client ID and any tenant.
        let validate () =
            let clientValid = Config.isClientId clientBox.Text
            let clientWrong = not (clientValid || isBlank clientBox.Text)
            clientHint.Foreground <- brush (if clientWrong then palette.Critical else palette.Subtle)
            save.IsEnabled <- clientValid && not (isBlank tenantBox.Text)
        clientBox.TextChanged.Add(fun _ -> validate ())
        tenantBox.TextChanged.Add(fun _ -> validate ())
        validate ()

        let panel = StackPanel(Margin = Thickness 24.0)
        for element in [ heading :> UIElement; intro; clientPanel; tenantPanel; buttons ] do
            panel.Children.Add element |> ignore
        window.Content <- panel
        window.Loaded.Add(fun _ -> clientBox.Focus() |> ignore)
        window.ShowDialog() |> ignore
        result
