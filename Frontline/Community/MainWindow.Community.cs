using System;
using System.Linq;
using System.Threading.Tasks;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FrontLine.Community;

namespace FrontLineOverlay;

public partial class MainWindow
{
    private CommunityService? _community;
    private Button? _communityButton;
    private Ellipse? _communityDot;
    private Grid? _communityFooter, _communityPage;
    private StackPanel? _communityBody;
    private TextBlock? _communitySettingLabel;
    private ToggleButton? _communityToggle;
    private DispatcherTimer? _communityTimer;
    private CancellationTokenSource? _communityCancel;
    private bool _communityEnabled, _communityBusy, _communityStopped;
    private DateTimeOffset _communityLastAttempt = DateTimeOffset.MinValue;
    private long _communitySeen;
    private string? _communityDirectory;

    internal bool CommunityAvailable => _communityFooter != null && !_communityStopped;

    private void InitializeCommunity()
    {
        if (_communityFooter != null || _communityStopped) return;
        try
        {
            // Package identity is a local distribution check, not remote Store attestation.
            uint length = 0;
            bool packaged = GetCurrentPackageFullName(ref length, IntPtr.Zero) == 122;
            if (!packaged)
            {
#if DEBUG
                if (!Environment.GetCommandLineArgs().Contains("--community-preview", StringComparer.Ordinal)) return;
#else
                return;
#endif
            }
            _communityDirectory = packaged
                ? System.IO.Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "Community")
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrontLineCommunityPreview");
            _communitySeen = long.TryParse(AppSettings.GetString("CommunityLastSeenId", "0"), NumberStyles.None, CultureInfo.InvariantCulture, out long seen) ? seen : 0;
            _communityEnabled = AppSettings.GetBool("ShowCommunityUpdates", true);
            _communityButton = new Button { Style = (Style)FindResource("SupportPillButton"), Margin = new Thickness(0,0,6,0), Tag = LoadSkipIcon("newspaper") ?? FallbackNewsIcon() };
            _communityButton.SetBinding(Control.ForegroundProperty, new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = BtnDonate, Mode = System.Windows.Data.BindingMode.OneWay });
            _communityButton.Click += CommunityOpen;
            _communityDot = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(Color.FromRgb(120,190,255)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0,0,5,0), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            _communityFooter = new Grid();
            _communityFooter.Children.Add(_communityButton);
            _communityFooter.Children.Add(_communityDot);
            SupportBar.Children.Insert(SupportBar.Children.IndexOf(BtnDonate), _communityFooter);

            var settings = new Grid { Margin = new Thickness(0,0,0,10) };
            settings.ColumnDefinitions.Add(new ColumnDefinition());
            settings.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _communitySettingLabel = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,10,0) };
            _communityToggle = new ToggleButton { Style = (Style)FindResource("ToggleSwitchNoLabelStyle"), IsChecked = _communityEnabled, VerticalAlignment = VerticalAlignment.Center };
            _communityToggle.Click += CommunityToggleChanged;
            Grid.SetColumn(_communityToggle,1);
            settings.Children.Add(_communitySettingLabel); settings.Children.Add(_communityToggle);
            var card = new Border { Padding = new Thickness(17), Margin = new Thickness(0,0,0,10), CornerRadius = new CornerRadius(14), Child = settings, BorderThickness = new Thickness(1) };
            card.SetResourceReference(Border.BackgroundProperty, "Settings.Raised");
            card.SetResourceReference(Border.BorderBrushProperty, "Settings.Border");
            settings.Margin = new Thickness(0);
            DependencyObject? telemetryCard = ChkTelemetry;
            while (telemetryCard != null && LogicalTreeHelper.GetParent(telemetryCard) != SettingsPanelApp)
                telemetryCard = LogicalTreeHelper.GetParent(telemetryCard);
            int telemetryIndex = telemetryCard is UIElement element ? SettingsPanelApp.Children.IndexOf(element) : -1;
            SettingsPanelApp.Children.Insert(telemetryIndex >= 0 ? telemetryIndex : SettingsPanelApp.Children.Count, card);
            _communityTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _communityTimer.Tick += (_, _) => CommunityTick();
            UpdateSupportBarLayout();
            UpdateTelemetrySettingsDisclosure();
            if (_communityEnabled) StartCommunity();
        }
        catch (Exception ex) { StopCommunity(); CrashReporter.Log(ex, "Community.Initialize"); }
    }

    private static ImageSource FallbackNewsIcon()
    {
        var geometry = Geometry.Parse("M2,2 H14 V14 H2 Z M4,5 H12 M4,8 H12 M4,11 H8");
        var drawing = new GeometryDrawing(null, new Pen(Brushes.White, 1.4), geometry);
        return new DrawingImage(drawing);
    }
    private string CommunityText(string en, string pt, string es, string id) => SettingsText(en,pt,es,id);
    private void UpdateCommunityChrome(bool compact, Thickness pad)
    {
        if (_communityButton == null || _communityFooter == null) return;
        string label = CommunityText("Updates", "Novidades", "Novedades", "Pembaruan");
        _communityButton.Content = compact ? "" : label;
        _communityButton.ToolTip = label;
        _communityButton.Padding = pad;
        _communityFooter.Visibility = _communityEnabled && !_communityStopped ? Visibility.Visible : Visibility.Collapsed;
        if (_communitySettingLabel != null) _communitySettingLabel.Text = CommunityText("Show updates & community button", "Mostrar novidades e comunidade na tela inicial", "Mostrar novedades y comunidad", "Tampilkan pembaruan dan komunitas");
        UpdateCommunityDot();
    }
    private void CommunityToggleChanged(object sender, RoutedEventArgs e)
    {
        _communityEnabled = _communityToggle?.IsChecked == true;
        AppSettings.SetBool("ShowCommunityUpdates", _communityEnabled);
        if (_communityEnabled) StartCommunity();
        else { _communityTimer?.Stop(); _communityCancel?.Cancel(); CommunityClose(); }
        UpdateSupportBarLayout();
    }
    private void StartCommunity()
    {
        if (_communityStopped || !_communityEnabled || _communityDirectory == null) return;
        try
        {
            _community ??= new CommunityService(_communityDirectory);
            _communityTimer?.Start();
            _communityLastAttempt = DateTimeOffset.MinValue;
            CommunityTick();
        }
        catch (Exception ex) { CrashReporter.Log(ex, "Community.Start"); }
    }
    private void CommunityTick()
    {
        if (!_communityEnabled || _communityStopped || _community == null) return;
        if (_community.Current is { } f && f.ExpiresAt <= DateTimeOffset.UtcNow)
        { _community.Revalidate(); RenderCommunity(); }
        UpdateCommunityDot();
        if (DateTimeOffset.UtcNow - _communityLastAttempt >= TimeSpan.FromHours(1)) _ = RefreshCommunityAsync();
    }
    private async Task RefreshCommunityAsync()
    {
        if (_communityBusy || !_communityEnabled || _communityStopped || _community == null) return;
        _communityBusy = true;
        _communityLastAttempt = DateTimeOffset.UtcNow;
        using var cts = new CancellationTokenSource();
        _communityCancel = cts;
        try { await _community.RefreshAsync(cts.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { CrashReporter.Log(ex, "Community.Refresh"); }
        finally
        {
            _communityBusy = false; _communityCancel = null;
            if (_communityEnabled && !_communityStopped) { RenderCommunity(); UpdateCommunityDot(); }
        }
    }
    private void UpdateCommunityDot()
    {
        if (_communityDot != null) _communityDot.Visibility = _communityEnabled && _community?.Current is { } f && f.ExpiresAt > DateTimeOffset.UtcNow && f.Id > _communitySeen ? Visibility.Visible : Visibility.Collapsed;
    }
    private void CommunityOpen(object sender, RoutedEventArgs e)
    {
        if (!_communityEnabled || _communityStopped || _communityPage != null || currentAppStatus != "IDLE") return;
        BtnMenu.IsChecked = false;
        SettingsPopup.IsOpen = false;
        _communityPage = new Grid { Background = new SolidColorBrush(Color.FromRgb(12,15,20)), ClipToBounds = true };
        Panel.SetZIndex(_communityPage,39);
        // Static vector artwork, behind the scrollable content and window controls.
        _communityPage.Children.Add(new CommunityBackground());
        var layout = new DockPanel { Margin = new Thickness(16,8,16,12), LastChildFill = true };
        var back = new Button { Content = "←  " + CommunityText("Updates & Community","Novidades e comunidade","Novedades y comunidad","Pembaruan & komunitas"), Foreground = Brushes.White, Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,0,120,8), Padding = new Thickness(0,5,0,5) };
        back.Template = CreateCommunityBackTemplate();
        back.FocusVisualStyle = null;
        back.Cursor = System.Windows.Input.Cursors.Hand;
        back.Padding = new Thickness(8,5,8,5);
        back.Margin = new Thickness(-8,0,120,8);
        back.Click += (_, _) => CommunityClose();
        DockPanel.SetDock(back,Dock.Top); layout.Children.Add(back);
        _communityBody = new StackPanel();
        layout.Children.Add(new ScrollViewer { Content = _communityBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _communityPage.Children.Add(layout); RootGrid.Children.Add(_communityPage);
        RenderCommunity();
        Telemetry.RecordCommunityOpened();
        CommunityTick();
    }
    // Keep the header button independent of the default WPF hover chrome.
    private static ControlTemplate CreateCommunityBackTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "BackChrome");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Control.Padding))
        { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentSourceProperty, "Content");
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        border.AppendChild(content);
        template.VisualTree = border;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(15,255,255,255)), "BackChrome"));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(26,255,255,255)), "BackChrome"));
        template.Triggers.Add(pressed);
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(100,255,255,255)), "BackChrome"));
        template.Triggers.Add(focus);
        return template;
    }
    private static TextBlock CommunityLabel(string text, double size, bool bold = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0,0,0,7) };
    private void RenderCommunity()
    {
        if (_communityBody == null) return;
        _communityBody.Children.Clear();
        if (_community?.Current is not { } f || f.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _communityBody.Children.Add(CommunityLabel(CommunityText("No verified updates available.", "Nenhuma novidade verificada disponível.", "No hay novedades verificadas.", "Tidak ada pembaruan terverifikasi."),14));
            return;
        }
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Margin = new Thickness(0,0,12,0) };
        var right = new StackPanel { Margin = new Thickness(12,0,0,0) }; Grid.SetColumn(right,1);
        // Select only content covered by the verified envelope; no translation service.
        string language = CommunityText("en", "pt", "es", "id");
        var localized = f.Content;
        if (language != "en" && f.Content.TryGetProperty("translations", out var translations)
            && translations.TryGetProperty(language, out var translation))
            localized = translation;
        var featured = localized.GetProperty("featured");
        var next = localized.GetProperty("whats_next");
        left.Children.Add(CommunityLabel(featured.GetProperty("title").GetString()!,23,true));
        left.Children.Add(CommunityLabel(featured.GetProperty("text").GetString()!,13));
        right.Children.Add(CommunityLabel(next.GetProperty("title").GetString()!,23,true));
        right.Children.Add(CommunityLabel(next.GetProperty("text").GetString()!,13));
        grid.Children.Add(left); grid.Children.Add(right); _communityBody.Children.Add(grid);
        if (f.Id > _communitySeen)
        {
            _communitySeen = f.Id;
            AppSettings.SetString("CommunityLastSeenId", f.Id.ToString(CultureInfo.InvariantCulture));
        }
        UpdateCommunityDot();
    }
    private void CommunityClose()
    {
        if (_communityPage != null) RootGrid.Children.Remove(_communityPage);
        _communityPage = null; _communityBody = null;
    }
    private void StopCommunity()
    {
        _communityStopped = true; _communityEnabled = false;
        _communityTimer?.Stop(); _communityCancel?.Cancel(); _community?.Dispose(); CommunityClose();
        if (_communityFooter != null) _communityFooter.Visibility = Visibility.Collapsed;
    }
}
