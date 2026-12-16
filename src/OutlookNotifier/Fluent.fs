namespace OutlookNotifier

open System
open System.Diagnostics
open System.Runtime.InteropServices
open System.Windows
open System.Windows.Automation
open System.Windows.Controls
open System.Windows.Documents
open System.Windows.Interop
open System.Windows.Markup
open System.Windows.Media
open Microsoft.Win32

/// The Windows 11 look shared by the Settings and first-run setup windows:
/// the light/dark palette, the Fluent control templates, and the small text
/// and control builders both windows lay themselves out with.
module Fluent =

    // ----- Theme (light/dark from the Windows personalization setting) -----

    type Palette =
        { IsDark: bool
          WindowBg: Color
          CardBg: Color
          CardBorder: Color
          Text: Color
          Subtle: Color
          /// Error text, Fluent's "critical" foreground.
          Critical: Color
          Accent: Color
          AccentHover: Color
          AccentText: Color
          ControlBg: Color
          ControlHover: Color
          ControlPressed: Color
          ControlBorder: Color
          NavHover: Color
          NavSelected: Color
          TrackBg: Color
          ThumbOuter: Color
          PopupBg: Color
          ToggleBorder: Color
          ScrollThumb: Color }

    let rgb (r, g, b) = Color.FromRgb(byte r, byte g, byte b)

    let darkPalette =
        { IsDark = true
          WindowBg = rgb (32, 32, 32)
          CardBg = rgb (43, 43, 43)
          CardBorder = rgb (29, 29, 29)
          Text = rgb (255, 255, 255)
          Subtle = rgb (200, 200, 200)
          Critical = rgb (255, 153, 164)
          Accent = rgb (96, 205, 255)
          AccentHover = rgb (88, 185, 230)
          AccentText = rgb (0, 0, 0)
          ControlBg = rgb (55, 55, 55)
          ControlHover = rgb (62, 62, 62)
          ControlPressed = rgb (48, 48, 48)
          ControlBorder = rgb (72, 72, 72)
          NavHover = rgb (41, 41, 41)
          NavSelected = rgb (47, 47, 47)
          TrackBg = rgb (150, 150, 150)
          ThumbOuter = rgb (69, 69, 69)
          PopupBg = rgb (44, 44, 44)
          ToggleBorder = rgb (200, 200, 200)
          ScrollThumb = rgb (159, 159, 159) }

    let lightPalette =
        { IsDark = false
          WindowBg = rgb (243, 243, 243)
          CardBg = rgb (251, 251, 251)
          CardBorder = rgb (229, 229, 229)
          Text = rgb (26, 26, 26)
          Subtle = rgb (96, 96, 96)
          Critical = rgb (196, 43, 28)
          Accent = rgb (0, 95, 184)
          AccentHover = rgb (26, 110, 196)
          AccentText = rgb (255, 255, 255)
          ControlBg = rgb (254, 254, 254)
          ControlHover = rgb (246, 246, 246)
          ControlPressed = rgb (240, 240, 240)
          ControlBorder = rgb (214, 214, 214)
          NavHover = rgb (234, 234, 234)
          NavSelected = rgb (230, 230, 230)
          TrackBg = rgb (138, 138, 138)
          ThumbOuter = rgb (255, 255, 255)
          PopupBg = rgb (249, 249, 249)
          ToggleBorder = rgb (120, 120, 120)
          ScrollThumb = rgb (138, 138, 138) }

    /// The DynamicResource keys every template below reads.
    let themeKeys (p: Palette) =
        [ "Text", p.Text
          "Subtle", p.Subtle
          "Accent", p.Accent
          "AccentHover", p.AccentHover
          "AccentText", p.AccentText
          "ControlBg", p.ControlBg
          "ControlHover", p.ControlHover
          "ControlPressed", p.ControlPressed
          "ControlBorder", p.ControlBorder
          "NavHover", p.NavHover
          "NavSelected", p.NavSelected
          "TrackBg", p.TrackBg
          "ThumbOuter", p.ThumbOuter
          "PopupBg", p.PopupBg
          "ToggleBorder", p.ToggleBorder
          "ScrollThumb", p.ScrollThumb ]

    let currentPalette () =
        let useLight =
            try
                use key =
                    Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")
                match key with
                | null -> true
                | k ->
                    match k.GetValue "AppsUseLightTheme" with
                    | :? int as v -> v <> 0
                    | _ -> true
            with _ -> true
        if useLight then lightPalette else darkPalette

    [<DllImport("dwmapi.dll")>]
    extern int private DwmSetWindowAttribute(IntPtr hwnd, int attr, int& value, int size)

    let setDarkTitleBar (hwnd: IntPtr) (dark: bool) =
        if hwnd <> IntPtr.Zero then
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 2004+/Win11)
            let mutable v = if dark then 1 else 0
            DwmSetWindowAttribute(hwnd, 20, &v, 4) |> ignore

    /// Segoe Fluent Icons (Windows 11), falling back to Segoe MDL2 Assets.
    module Glyph =
        let font = FontFamily "Segoe Fluent Icons, Segoe MDL2 Assets"
        let settings = ""
        let calendar = ""
        let mail = ""
        let contact = ""
        let info = ""
        let pin = ""
        let sync = ""
        let refresh = ""
        let monitor = ""
        let clock = ""
        let volume = ""
        let speakers = ""
        let history = ""
        let folder = ""
        let lock = ""
        let add = ""
        let remove = ""
        let close = ""

    // Fluent-style control templates. Colours are DynamicResource keys (see
    // `themeKeys`) set on each window, so one dictionary serves light and dark.
    let stylesXaml =
        """<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">

  <Style x:Key="ToggleSwitch" TargetType="ToggleButton">
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ToggleButton">
          <Border x:Name="track" Width="40" Height="20" CornerRadius="10" Background="Transparent"
                  BorderThickness="1" BorderBrush="{DynamicResource ToggleBorder}" SnapsToDevicePixels="True">
            <Ellipse x:Name="thumb" Width="12" Height="12" HorizontalAlignment="Left" VerticalAlignment="Center"
                     Margin="4,0,0,0" Fill="{DynamicResource Subtle}"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="track" Property="Background" Value="{DynamicResource ControlHover}"/>
            </Trigger>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="track" Property="Background" Value="{DynamicResource Accent}"/>
              <Setter TargetName="track" Property="BorderBrush" Value="{DynamicResource Accent}"/>
              <Setter TargetName="thumb" Property="HorizontalAlignment" Value="Right"/>
              <Setter TargetName="thumb" Property="Margin" Value="0,0,4,0"/>
              <Setter TargetName="thumb" Property="Fill" Value="{DynamicResource AccentText}"/>
            </Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="track" Property="BorderThickness" Value="2"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Btn" TargetType="Button">
    <Setter Property="Foreground" Value="{DynamicResource Text}"/>
    <Setter Property="Background" Value="{DynamicResource ControlBg}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ControlBorder}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="Padding" Value="12,0"/>
    <Setter Property="MinHeight" Value="32"/>
    <Setter Property="MinWidth" Value="72"/>
    <Setter Property="FontSize" Value="14"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="HorizontalContentAlignment" Value="Center"/>
    <Setter Property="VerticalContentAlignment" Value="Center"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="4"
                  Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                              VerticalAlignment="{TemplateBinding VerticalContentAlignment}"/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="{DynamicResource ControlHover}"/>
      </Trigger>
      <Trigger Property="IsPressed" Value="True">
        <Setter Property="Background" Value="{DynamicResource ControlPressed}"/>
      </Trigger>
      <Trigger Property="IsKeyboardFocused" Value="True">
        <Setter Property="BorderBrush" Value="{DynamicResource Text}"/>
      </Trigger>
      <Trigger Property="IsEnabled" Value="False">
        <Setter Property="Opacity" Value="0.5"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="AccentBtn" TargetType="Button" BasedOn="{StaticResource Btn}">
    <Setter Property="Background" Value="{DynamicResource Accent}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource Accent}"/>
    <Setter Property="Foreground" Value="{DynamicResource AccentText}"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="{DynamicResource AccentHover}"/>
      </Trigger>
      <Trigger Property="IsPressed" Value="True">
        <Setter Property="Background" Value="{DynamicResource AccentHover}"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="IconBtn" TargetType="Button" BasedOn="{StaticResource Btn}">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="MinWidth" Value="32"/>
    <Setter Property="MinHeight" Value="28"/>
    <Setter Property="Padding" Value="0"/>
    <Setter Property="FontFamily" Value="Segoe Fluent Icons, Segoe MDL2 Assets"/>
    <Setter Property="FontSize" Value="12"/>
  </Style>

  <Style x:Key="PillBtn" TargetType="Button" BasedOn="{StaticResource Btn}">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="Foreground" Value="{DynamicResource Accent}"/>
    <Setter Property="MinHeight" Value="30"/>
    <Setter Property="Height" Value="30"/>
    <Setter Property="MinWidth" Value="0"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="15"
                  Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Field" TargetType="TextBox">
    <Setter Property="Foreground" Value="{DynamicResource Text}"/>
    <Setter Property="CaretBrush" Value="{DynamicResource Text}"/>
    <Setter Property="Background" Value="{DynamicResource ControlBg}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource ControlBorder}"/>
    <Setter Property="FontSize" Value="14"/>
    <Setter Property="MinHeight" Value="32"/>
    <Setter Property="Padding" Value="8,4"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="TextBox">
          <Border x:Name="bd" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="1" CornerRadius="4" SnapsToDevicePixels="True">
            <Grid>
              <ScrollViewer x:Name="PART_ContentHost" Margin="{TemplateBinding Padding}" VerticalAlignment="Center"/>
              <Border x:Name="focusLine" Height="2" VerticalAlignment="Bottom" CornerRadius="0,0,4,4"
                      Background="{DynamicResource Accent}" Visibility="Collapsed"/>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="bd" Property="Background" Value="{DynamicResource ControlHover}"/>
            </Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="focusLine" Property="Visibility" Value="Visible"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="ComboItem" TargetType="ComboBoxItem">
    <Setter Property="Foreground" Value="{DynamicResource Text}"/>
    <Setter Property="Padding" Value="10,6"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ComboBoxItem">
          <Border x:Name="bd" Background="Transparent" CornerRadius="4" Margin="4,1" Padding="{TemplateBinding Padding}">
            <ContentPresenter VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsSelected" Value="True">
              <Setter TargetName="bd" Property="Background" Value="{DynamicResource NavSelected}"/>
            </Trigger>
            <Trigger Property="IsHighlighted" Value="True">
              <Setter TargetName="bd" Property="Background" Value="{DynamicResource ControlHover}"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Combo" TargetType="ComboBox">
    <Setter Property="Foreground" Value="{DynamicResource Text}"/>
    <Setter Property="FontSize" Value="14"/>
    <Setter Property="MinHeight" Value="32"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="ItemContainerStyle" Value="{StaticResource ComboItem}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ComboBox">
          <Grid>
            <ToggleButton Focusable="False" ClickMode="Press" Cursor="Hand"
                          IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
              <ToggleButton.Template>
                <ControlTemplate TargetType="ToggleButton">
                  <Border x:Name="bd" Background="{DynamicResource ControlBg}" BorderBrush="{DynamicResource ControlBorder}"
                          BorderThickness="1" CornerRadius="4" SnapsToDevicePixels="True">
                    <TextBlock Text="&#xE70D;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="10"
                               Foreground="{DynamicResource Subtle}" HorizontalAlignment="Right"
                               VerticalAlignment="Center" Margin="0,0,12,0"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                      <Setter TargetName="bd" Property="Background" Value="{DynamicResource ControlHover}"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </ToggleButton.Template>
            </ToggleButton>
            <ContentPresenter IsHitTestVisible="False" Margin="12,0,32,0" VerticalAlignment="Center"
                              HorizontalAlignment="Left" Content="{TemplateBinding SelectionBoxItem}"
                              ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"/>
            <Popup x:Name="PART_Popup" Placement="Bottom" AllowsTransparency="True" Focusable="False"
                   PopupAnimation="Fade" IsOpen="{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}}">
              <Border Background="{DynamicResource PopupBg}" BorderBrush="{DynamicResource ControlBorder}"
                      BorderThickness="1" CornerRadius="6" Padding="0,4" Margin="0,2,0,0"
                      MinWidth="{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent}}"
                      MaxHeight="{TemplateBinding MaxDropDownHeight}">
                <ScrollViewer>
                  <ItemsPresenter/>
                </ScrollViewer>
              </Border>
            </Popup>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="SliderRepeat" TargetType="RepeatButton">
    <Setter Property="Focusable" Value="False"/>
    <Setter Property="IsTabStop" Value="False"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="RepeatButton">
          <Border Background="Transparent">
            <Border Height="4" CornerRadius="2" VerticalAlignment="Center" Background="{TemplateBinding Background}"/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="SliderThumb" TargetType="Thumb">
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Thumb">
          <Grid Width="20" Height="20">
            <Ellipse Fill="{DynamicResource ThumbOuter}" Stroke="{DynamicResource ControlBorder}" StrokeThickness="1"/>
            <Ellipse x:Name="dot" Width="10" Height="10" Fill="{DynamicResource Accent}"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="dot" Property="Width" Value="12"/>
              <Setter TargetName="dot" Property="Height" Value="12"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="FluentSlider" TargetType="Slider">
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Slider">
          <Grid MinHeight="24" Background="Transparent">
            <Track x:Name="PART_Track">
              <Track.DecreaseRepeatButton>
                <RepeatButton Style="{StaticResource SliderRepeat}" Background="{DynamicResource Accent}"
                              Command="{x:Static Slider.DecreaseLarge}"/>
              </Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton>
                <RepeatButton Style="{StaticResource SliderRepeat}" Background="{DynamicResource TrackBg}"
                              Command="{x:Static Slider.IncreaseLarge}"/>
              </Track.IncreaseRepeatButton>
              <Track.Thumb>
                <Thumb Style="{StaticResource SliderThumb}"/>
              </Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="NavItem" TargetType="ListBoxItem">
    <Setter Property="Foreground" Value="{DynamicResource Text}"/>
    <Setter Property="FontSize" Value="14"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ListBoxItem">
          <Border x:Name="bd" Background="Transparent" CornerRadius="4" Height="36" Margin="0,2">
            <Grid>
              <Border x:Name="pill" Width="3" Height="16" CornerRadius="1.5" Background="{DynamicResource Accent}"
                      HorizontalAlignment="Left" VerticalAlignment="Center" Visibility="Collapsed"/>
              <ContentPresenter Margin="14,0,12,0" VerticalAlignment="Center"/>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="bd" Property="Background" Value="{DynamicResource NavHover}"/>
            </Trigger>
            <Trigger Property="IsSelected" Value="True">
              <Setter TargetName="bd" Property="Background" Value="{DynamicResource NavSelected}"/>
              <Setter TargetName="pill" Property="Visibility" Value="Visible"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="ScrollBar">
    <Style.Triggers>
      <Trigger Property="Orientation" Value="Vertical">
        <Setter Property="Width" Value="12"/>
        <Setter Property="MinWidth" Value="12"/>
        <Setter Property="Template">
          <Setter.Value>
            <ControlTemplate TargetType="ScrollBar">
              <Grid Background="Transparent">
                <Track x:Name="PART_Track" Orientation="Vertical" IsDirectionReversed="True">
                  <Track.Thumb>
                    <Thumb>
                      <Thumb.Template>
                        <ControlTemplate TargetType="Thumb">
                          <Border x:Name="bar" Width="4" CornerRadius="2" HorizontalAlignment="Center"
                                  Background="{DynamicResource ScrollThumb}"/>
                          <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                              <Setter TargetName="bar" Property="Width" Value="8"/>
                              <Setter TargetName="bar" Property="CornerRadius" Value="4"/>
                            </Trigger>
                          </ControlTemplate.Triggers>
                        </ControlTemplate>
                      </Thumb.Template>
                    </Thumb>
                  </Track.Thumb>
                </Track>
              </Grid>
            </ControlTemplate>
          </Setter.Value>
        </Setter>
      </Trigger>
    </Style.Triggers>
  </Style>

</ResourceDictionary>"""

    let brush (c: Color) = SolidColorBrush c :> Brush

    let fontFamily = FontFamily "Segoe UI Variable Text, Segoe UI"

    /// Parsed per window: a ResourceDictionary belongs to the thread and
    /// window tree that first uses it.
    let loadStyles () = XamlReader.Parse stylesXaml :?> ResourceDictionary

    let private style (styles: ResourceDictionary) (key: string) = styles.[key] :?> Style

    /// The brushes every template reads, plus chrome.
    let applyTheme (palette: Palette) (w: Window) =
        for (key, c) in themeKeys palette do
            w.Resources.[key] <- brush c
        w.Background <- brush palette.WindowBg
        w.Foreground <- brush palette.Text
        w.FontFamily <- fontFamily
        w.FontSize <- 14.0
        w.SourceInitialized.Add(fun _ ->
            setDarkTitleBar (WindowInteropHelper(w).Handle) palette.IsDark)

    let text (s: string) size weight color =
        TextBlock(
            Text = s,
            FontSize = size,
            FontWeight = weight,
            FontFamily = fontFamily,
            Foreground = brush color,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center)

    let note (palette: Palette) (s: string) =
        let t = text s 12.0 FontWeights.Normal palette.Subtle
        t.Margin <- Thickness(2.0, 4.0, 2.0, 4.0)
        t :> UIElement

    let button (styles: ResourceDictionary) (label: string) (onClick: unit -> unit) =
        let b = Button(Content = label, Style = style styles "Btn")
        b.Click.Add(fun _ -> onClick ())
        b

    let accentButton (styles: ResourceDictionary) (label: string) (onClick: unit -> unit) =
        let b = button styles label onClick
        b.Style <- style styles "AccentBtn"
        b

    let input (styles: ResourceDictionary) (name: string) (value: string) =
        let box = TextBox(Text = value, Style = style styles "Field")
        AutomationProperties.SetName(box, name)
        box

    /// A right-aligned primary + Cancel row; the primary is the default button.
    let dialogButtons (styles: ResourceDictionary) (primaryLabel: string) (onPrimary: unit -> unit) =
        let row =
            StackPanel(
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = Thickness(0.0, 8.0, 0.0, 0.0))
        let primary = accentButton styles primaryLabel onPrimary
        primary.IsDefault <- true
        primary.Margin <- Thickness(0.0, 0.0, 8.0, 0.0)
        let cancel = button styles "Cancel" ignore
        cancel.IsCancel <- true
        row.Children.Add primary |> ignore
        row.Children.Add cancel |> ignore
        row, primary

    let labelled (palette: Palette) (panel: StackPanel) (label: string) (box: TextBox) =
        let l = text label 14.0 FontWeights.Normal palette.Text
        l.Margin <- Thickness(0.0, 0.0, 0.0, 6.0)
        box.Margin <- Thickness(0.0, 0.0, 0.0, 16.0)
        panel.Children.Add l |> ignore
        panel.Children.Add box |> ignore

    let private setupHelpUrl =
        "https://github.com/daniellittledev/meeting-notifier#first-run-setup"

    /// Subtle text ending in a "How do I get these?" link to the setup docs.
    let registrationHelp (palette: Palette) (lead: string) =
        let help = text "" 12.0 FontWeights.Normal palette.Subtle
        help.Inlines.Add(Run lead)
        let link =
            Hyperlink(
                Run "How do I get these?",
                NavigateUri = Uri setupHelpUrl,
                Foreground = brush palette.Accent)
        link.RequestNavigate.Add(fun e ->
            (try Process.Start(ProcessStartInfo(e.Uri.AbsoluteUri, UseShellExecute = true)) |> ignore
             with _ -> ())
            e.Handled <- true)
        help.Inlines.Add link
        help
