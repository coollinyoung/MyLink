using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    private ConnectionFeatures Features => QuickIdentity.Features;
    private bool idEnabled = true, ipEnabled, privateAssistEnabled = true, savingIp, featuresReady;
    private bool UsingPrivateAssist => AssistUri == AssistConnection.Center && target != null &&
        service?.SupportsPrivateAssist == true && privateAssistEnabled;
    internal Uri ActiveAssistUri() => UsingPrivateAssist ? service.PrivateAssistUri : AssistUri;
    private bool MenuOpen => FeatureMenu.Visibility == Visibility.Visible;
    private bool ConnectionPage => DevicesPage.Visibility == Visibility.Visible ||
        WelcomePage.Visibility == Visibility.Visible || AddressPage.Visibility == Visibility.Visible;
    private bool preferIpDial;
    private static bool NumericAddress(string value) => IpTarget.LooksLikeIp(value) &&
        value.All(c => char.IsAsciiDigit(c) || c is '.' or ':' or ' ');
    private static bool NumberInput(string value) => AssistIdentity.Valid(value.Replace(" ", "").Replace("-", ""));
    private bool IpInput => ipEnabled && (NumericAddress(AssistInput.Text) ||
        (AssistInput.Text.Length == 0 && (preferIpDial || !idEnabled)));
    private string? oldDestination;
    private readonly DispatcherTimer ipRefresh = new() { Interval = TimeSpan.FromSeconds(5) };

    private void InitializeFeatures()
    {
        if (featuresReady) return;
        try
        {
            var s = Features.Value;
            featuresReady = true;
            idEnabled = s.Id;
            ipEnabled = s.Ip;
            privateAssistEnabled = s.PrivateAssist;
            ipRefresh.Tick += (_, _) => RefreshListeners();
            RefreshListeners();
        }
        catch
        {
            featuresReady = idEnabled = ipEnabled = false;
            StopIpReceiver(failed: true);
            FeatureButton.IsEnabled = false;
            FeatureButton.ToolTip = "無法讀取本機功能設定。ID 連線和 IP 直連已停用。";
        }
    }

    private void RefreshButtons()
    {
        bool allFree = !HasAnyCall && invitation == null && ipDial == null && !EditingAccess;
        bool canDial = hostCall == null && !ViewerConnecting && invitation == null && ipDial == null && !EditingAccess;
        AssistSwitch.Visibility = VisibleIf(!StandaloneHome && ConnectionPage && idEnabled);
        IpSwitch.Visibility = VisibleIf(!StandaloneHome && ConnectionPage && ipEnabled);
        IpSwitch.IsEnabled = allFree;
        AssistPage.Visibility = VisibleIf(OnHome);
        IdCard.Visibility = VisibleIf(OnHome && idEnabled);
        IpCard.Visibility = VisibleIf(OnHome && ipEnabled);
        CloudDiagram.Visibility = VisibleIf(!OnHome || (!idEnabled && !ipEnabled));
        SideNote.Visibility = VisibleIf(!StandaloneHome);
        if (!OnHome) return;
        ConnectionGuide.Text = idEnabled ? "請先核對雙方 ID。無人值守連入時可控制鍵鼠，預設分享系統聲音。" :
            "IP 直連可離線使用。請先核對對方位址，勿將密碼交給陌生人。";
        ConnectionNote.Text = !idEnabled ? "IP 直連只使用私有網路，不會改用雲端中繼。" :
            "ID 連線優先使用區網，無法直連時會透過 Cloudflare 中繼。" +
            (ipEnabled ? "IP 直連只使用私有網路。" : "");
        DialLabel.Text = (idEnabled, ipEnabled) switch {
            (true, true) => "對方的 ID、IP 位址或裝置別名",
            (true, false) => "對方的 ID 或裝置別名",
            (false, true) => "對方的 IP 位址或裝置別名",
            _ => "管理裝置名稱或別名"
        };
        System.Windows.Automation.AutomationProperties.SetName(AssistInput, DialLabel.Text);
        bool receiving = CanAssist && !QuickIdentity.Paused;
        string? assistColo = ServiceBridgeConnected ? serviceLiveStatus?.Colo : assist?.Colo;
        string assistTag = UsingPrivateAssist
            ? (string.IsNullOrWhiteSpace(assistColo) ? "亞太專屬" : $"亞太專屬 · {assistColo}")
            : (string.IsNullOrWhiteSpace(assistColo) ? "" : assistColo);
        AssistState.Text = !CanAssist ? "●  ID 連線中…"
            : !receiving ? "●  ID 已連線 · 暫停接收"
            : string.IsNullOrEmpty(assistTag) ? "●  ID 已連線"
            : $"●  ID 已連線 · {assistTag}";
        AssistState.Foreground = (System.Windows.Media.Brush)Resources[receiving ? "SideOnline" : "SideMuted"];
        var address = AssistInput.Text.Trim();
        DialAssist.IsEnabled = canDial && (NumberInput(address) ? CanAssist :
            NumericAddress(address) ? ipEnabled : CanAssist || ipEnabled || DevicesPage.Visibility == Visibility.Visible);
        UseAccess.Visibility = VisibleIf(idEnabled && !IpInput);
        IpPasswordLabel.Visibility = VisibleIf(IpInput);
    }

    private void DestinationChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (AccessPassword == null || !OnHome) return;
        if (oldDestination != AssistInput.Text)
        {
            oldDestination = AssistInput.Text;
            if (ipDial == null && !HasAnyCall && invitation == null) AssistInfo.Text = "";
            RefreshAccessChoice();
        }
        RefreshButtons();
    }

    private void EnterIp(object sender, RoutedEventArgs e)
    {
        if (!ipEnabled || !IpSwitch.IsVisible) return;
        preferIpDial = true;
        EnterAssist();
        if (!OnHome) preferIpDial = false;
    }

    private void OpenFeatures(object sender, RoutedEventArgs e)
    {
        if (busy || !featuresReady || invitation != null || EditingAccess || EditingDevice || ipDial != null ||
            (!StandaloneHome && !ConnectionPage)) { Notice("請先完成目前操作再開啟功能表。", true); return; }
        MenuVersionBadge.Text = "v" + SoftwareUpdate.Current;
        ChangelogRows.ItemsSource ??= ReleaseChangelog.Entries;
        LoadLaunchSettings();
        FeatureStatus.Text = "";
        FeatureMenu.Visibility = Visibility.Visible;
        Dashboard.IsEnabled = false;
        RefreshListeners();
        MenuTab(FeaturesTab, e);
        FeatureScroll.ScrollToTop();
        CloseMenu.Focus();
    }

    private void FeatureKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (pendingClear != null) MenuTab(HistoryPage.IsVisible ? HistoryTab : TrustTab, e);
        else CloseFeatures(sender, e);
    }

    private void CloseFeatures(object sender, RoutedEventArgs e)
    {
        if (savingIp || generatingCode) return;
        ResetIpEditor();
        CodeText.Text = TrustId.Text = "";
        pendingClear = null;
        ConfirmSecurity.Visibility = Visibility.Collapsed;
        FeatureMenu.Visibility = Visibility.Collapsed;
        Dashboard.IsEnabled = true;
        FeatureButton.Focus();
        RefreshAssist();
    }

    private void RefreshFeatures()
    {
        if (!featuresReady) return;
        var r = Features.Value.Receiver;
        bool editing = IpSetup.Visibility == Visibility.Visible;
        bool canEditSafety = !savingIp && !editing && !generatingCode && !HasAnyCall;
        IdFeature.IsChecked = idEnabled;
        IpFeature.IsChecked = ipEnabled;
        bool hasPrivateAssist = idEnabled && AssistUri == AssistConnection.Center && target != null && service?.SupportsPrivateAssist == true;
        PrivateAssistPanel.Visibility = VisibleIf(hasPrivateAssist);
        if (hasPrivateAssist)
        {
            PrivateAssistFeature.IsChecked = privateAssistEnabled;
            PrivateAssistFeature.IsEnabled = !savingIp && !editing && !HasAnyCall && invitation == null;
            string? colo = ServiceBridgeConnected ? serviceLiveStatus?.Colo : (assist?.Colo ?? service?.Colo);
            PrivateAssistInfo.Text = privateAssistEnabled
                ? (string.IsNullOrWhiteSpace(colo)
                    ? "已啟用個人雲專屬亞太 ID 中心，享有低延遲與 900 KiB 高速單幀中繼。切換中心會配發新的 9 位數 ID。"
                    : $"已啟用個人雲專屬亞太 ID 中心（節點：{colo}），享有低延遲與 900 KiB 高速單幀中繼。切換中心會配發新的 9 位數 ID。")
                : "目前使用官方公開 ID 中心。開啟後將自動改用你的個人雲亞太 ID 中心（更快、獨立專屬）。";
        }
        bool onlyIpCalls = HasAnyCall && (hostCall == null || hostCall.Ip != null) && viewerCalls.All(c => c.Ip != null);
        ReceiveIp.IsChecked = r != null;
        ListenerInfo.Visibility = VisibleIf(!editing);
        IdFeature.IsEnabled = !savingIp && !editing && !HasAnyCall;
        IpFeature.IsEnabled = !savingIp && !editing && (!HasAnyCall || onlyIpCalls);
        IpOptions.Visibility = VisibleIf(ipEnabled);
        ReceiveIp.IsEnabled = !savingIp && !editing && (!HasAnyCall || (hostCall is { Ip: not null } && viewerCalls.Count == 0));
        EditIp.Visibility = VisibleIf(!editing && r != null);
        if (FeatureMenu.Visibility == Visibility.Visible)
        {
            StartInTray.IsEnabled = canEditSafety;
            AutoStart.IsEnabled = canEditSafety && shortcutAvailable;
            PolicyCard.IsEnabled = canEditSafety;
            FeaturesTab.IsEnabled = !savingIp && !editing && !generatingCode;
            TrustTab.IsEnabled = canEditSafety;
            HistoryTab.IsEnabled = !savingIp && !editing && !generatingCode;
            ChangelogTab.IsEnabled = !savingIp && !editing && !generatingCode;
        }
        EditIp.IsEnabled = !HasAnyCall;
        CloseMenu.IsEnabled = !savingIp && !generatingCode;
        IpSetup.IsEnabled = !savingIp;
        RefreshButtons();
    }

    private void FeatureClick(object sender, RoutedEventArgs e)
    {
        bool onlyIpCalls = HasAnyCall && (hostCall == null || hostCall.Ip != null) && viewerCalls.All(c => c.Ip != null);
        if (savingIp || !MenuOpen || ipDial != null || invitation != null ||
            HasAnyCall && (!onlyIpCalls || sender == IdFeature)) { RefreshFeatures(); return; }
        bool id = IdFeature.IsChecked == true, ip = IpFeature.IsChecked == true;
        var settings = Features.Value;
        if (!SaveFeatures(settings with { Id = id, Ip = ip, Receiver = ip ? settings.Receiver : null })) return;
        idEnabled = id;
        ipEnabled = ip;
        if (!id) StopAssistService();
        else StartAssistService();
        if (!ip)
        {
            StopIpReceiver();
            foreach (var v in viewerCalls.Where(c => c.Ip != null).ToArray())
                EndDesktop(v, message: "已關閉 IP 直連。");
        }
        if (StandaloneHome && !id && !ip)
        {
            CancelRestore();
            StandaloneHome = false;
        }
        ClearDial();
        RefreshListeners();
        ShowMode();
    }

    private void PrivateAssistClick(object sender, RoutedEventArgs e)
    {
        if (savingIp || !MenuOpen || ipDial != null || invitation != null || HasAnyCall)
        {
            RefreshFeatures();
            return;
        }
        bool enabled = PrivateAssistFeature.IsChecked == true;
        if (!SaveFeatures(Features.Value with { PrivateAssist = enabled })) return;
        privateAssistEnabled = enabled;
        ReconcileAssistCenter(explicitChange: true);
        RefreshFeatures();
    }

    private bool SaveFeatures(FeatureState state)
    {
        try { Features.Save(state); FeatureStatus.Text = ""; return true; }
        catch
        {
            if (state.Receiver == null && Features.Value.Receiver != null) StopIpReceiver(failed: true);
            FeatureStatus.Text = "無法儲存，請確認本機寫入權限。若要停止接收，請關閉程式。";
            RefreshFeatures();
            return false;
        }
    }

    private void ReceiveIpClick(object sender, RoutedEventArgs e)
    {
        if (ReceiveIp.IsChecked == true) { EditIpClick(sender, e); return; }
        if (SaveFeatures(Features.Value with { Receiver = null }))
        {
            StopIpReceiver();
            RefreshListeners();
        }
    }

    private void EditIpClick(object sender, RoutedEventArgs e)
    {
        if (!MenuOpen || !ipEnabled || HasAnyCall || savingIp) return;
        FeatureStatus.Text = "";
        IpSetup.Visibility = Visibility.Visible;
        IpPort.Text = (Features.Value.Receiver?.Port ?? IpTarget.DefaultPort).ToString();
        RefreshFeatures();
        NewIpPassword.Focus();
        Dispatcher.InvokeAsync(FeatureScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    private void ResetIpEditor()
    {
        NewIpPassword.Clear();
        RepeatIpPassword.Clear();
        IpSetup.Visibility = Visibility.Collapsed;
    }

    private void CancelIpClick(object sender, RoutedEventArgs e)
    {
        if (savingIp) return;
        ResetIpEditor();
        FeatureStatus.Text = "";
        RefreshFeatures();
    }

    private async void SaveIpClick(object sender, RoutedEventArgs e)
    {
        if (!IpSetup.IsVisible || !ipEnabled || savingIp || HasAnyCall || ipDial != null) return;
        var password = NewIpPassword.Password;
        if (!AssistPassword.Valid(password))
            FeatureStatus.Text = "密碼至少 8 碼，需包含大寫英文字母及符號。";
        else if (password != RepeatIpPassword.Password) FeatureStatus.Text = "兩次輸入的密碼不同。";
        else if (!int.TryParse(IpPort.Text, out int port) || port is < 1024 or > 65535)
            FeatureStatus.Text = "連接埠請輸入 1024 到 65535。";
        else
        {
            savingIp = true;
            RefreshFeatures();
            var previous = Features.Value.Receiver?.Certificate ?? Features.Value.InactiveCertificate;
            try
            {
                FeatureStatus.Text = "正在保護密碼…";
                var next = await Task.Run(() => IpReceiver.Create(password, port, previous));
                if (!MenuOpen || HasAnyCall || !IsLoaded) return;
                if (SaveFeatures(Features.Value with { Receiver = next, Failures = 0, Until = 0 }))
                {
                    StopIpReceiver();
                    ResetIpEditor();
                    RefreshListeners();
                }
            }
            catch { FeatureStatus.Text = "無法建立本機憑證或儲存密碼。請檢查 Windows 帳戶權限。"; }
            finally { savingIp = false; RefreshFeatures(); }
        }
        if (MenuOpen) FeatureScroll.ScrollToEnd();
    }

    private void CopyIp(object sender, RoutedEventArgs e)
    {
        bool home = sender == CopyHomeIp;
        if ((home ? HomeIp : IpList).SelectedItem is not string address) return;
        try
        {
            Clipboard.SetText(address);
            if (home) Notice("已複製本機 IP 位址。");
            else FeatureStatus.Text = "已複製連線位址。";
        }
        catch
        {
            if (home) Notice("無法使用剪貼簿。", true);
            else FeatureStatus.Text = "無法使用剪貼簿。";
        }
    }
}
