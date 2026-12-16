namespace OutlookNotifier

open System
open System.Diagnostics
open System.Drawing
open System.Windows.Forms

/// First-run configuration dialog. Collects the Azure AD app-registration
/// values the app needs before it can authenticate, so users don't have to
/// hand-edit config.json. Returns the entered (clientId, tenantId) on Save,
/// or None if the user cancelled.
module SetupDialog =

    [<Literal>]
    let private helpUrl =
        "https://github.com/daniellittledev/meeting-notifier#first-run-setup"

    let show (current: Config.AppConfig) : (string * string) option =
        use form =
            new Form(
                Text = "Outlook Notifier — setup",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = true,
                ClientSize = Size(460, 270))

        let intro =
            new Label(
                Text =
                    "Outlook Notifier needs an Azure AD app registration to "
                    + "read your calendar. Enter its Application (client) ID "
                    + "and Directory (tenant) ID, or ask a teammate who has one.",
                AutoSize = false,
                Location = Point(16, 14),
                Size = Size(428, 48))

        let helpLink =
            new LinkLabel(
                Text = "How do I get these?",
                AutoSize = true,
                Location = Point(16, 62))
        helpLink.LinkClicked.Add(fun _ ->
            try
                Process.Start(ProcessStartInfo(helpUrl, UseShellExecute = true))
                |> ignore
            with _ -> ())

        let clientLabel =
            new Label(Text = "Client ID:", AutoSize = true, Location = Point(16, 102))
        let clientBox =
            new TextBox(
                Location = Point(120, 98),
                Size = Size(324, 23),
                Text = current.ClientId)

        let clientHint =
            new Label(
                Text = "Should look like 00000000-0000-0000-0000-000000000000",
                ForeColor = Color.Firebrick,
                AutoSize = true,
                Location = Point(120, 124))

        let tenantLabel =
            new Label(Text = "Tenant ID:", AutoSize = true, Location = Point(16, 152))
        let tenantBox =
            new TextBox(
                Location = Point(120, 148),
                Size = Size(324, 23),
                Text = current.TenantId)
        let tenantHint =
            new Label(
                Text = "A GUID, or your organisation's domain, e.g. contoso.com",
                ForeColor = SystemColors.GrayText,
                AutoSize = true,
                Location = Point(120, 174))

        let saveButton =
            new Button(
                Text = "Save",
                DialogResult = DialogResult.OK,
                Location = Point(268, 224),
                Size = Size(84, 30))
        let cancelButton =
            new Button(
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Location = Point(360, 224),
                Size = Size(84, 30))

        // Only allow saving once the client ID is a GUID and a tenant is given.
        // The hint stays hidden until something has been typed.
        let validate () =
            let clientValid = Config.isClientId clientBox.Text
            clientHint.Visible <- not (clientValid || String.IsNullOrWhiteSpace clientBox.Text)
            saveButton.Enabled <-
                clientValid && not (String.IsNullOrWhiteSpace tenantBox.Text)
        clientBox.TextChanged.Add(fun _ -> validate ())
        tenantBox.TextChanged.Add(fun _ -> validate ())
        validate ()

        form.Controls.AddRange(
            [| intro :> Control
               helpLink :> Control
               clientLabel :> Control
               clientBox :> Control
               clientHint :> Control
               tenantLabel :> Control
               tenantBox :> Control
               tenantHint :> Control
               saveButton :> Control
               cancelButton :> Control |])
        form.AcceptButton <- saveButton
        form.CancelButton <- cancelButton

        match form.ShowDialog() with
        | DialogResult.OK -> Some(clientBox.Text.Trim(), tenantBox.Text.Trim())
        | _ -> None
