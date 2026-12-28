// ==============================================================================
// CTS ZERO TRUST ENGINE - AGNOSTIC SDUI DESKTOP CLIENT CONTROLLER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

public partial class MainWindow : Window
{
    private readonly DaemonGatewayClient _api;
    private readonly SduiRenderer _sduiRenderer;
    private readonly DispatcherTimer _syncTimer;
    private readonly DispatcherTimer _ttlTicker;

    private readonly ObservableCollection<LocalProfileModel> _savedProfiles = new();

    private ulong _lastKnownStateVersion;
    private bool _statePollInFlight;
    private bool _adoptNextStateVersionSilently;
    private int _remainingTtlSeconds;
    private string? _pendingCaiBase64;
    private string? _pendingCaiLocalPath;
    private string _workspaceTitle = "Zero Trust Workspace";
    private string _activeInlineAppId = string.Empty;
    private readonly System.Collections.Generic.List<SduiStandaloneAppWindow> _standaloneAppWindows = new();

    public MainWindow()
    {
        InitializeComponent();
        CtsDiagnosticWindow.EnsureCaptureInitialised();

        _api = new DaemonGatewayClient();
        _sduiRenderer = new SduiRenderer(this, _api);
        _sduiRenderer.OnOperatorAvatarUpdated += HandleOperatorAvatarUpdated;

        SavedProfilesList.ItemsSource = _savedProfiles;

        // Wire live diagnostic logs into the F12 trace console
        CtsDiagnostics.OnLogEmitted += HandleDiagnosticTrace;

        // Wire Dual-TTL updates and server-enforced auto-logout / anti-scrape events
        _api.OnTtlUpdated += HandleTtlHeaderUpdated;
        _api.OnSessionTerminated += HandleServerSessionTerminated;

        // 3-second silent state poller (sends X-CTS-Silent-Poll: true so idle TTL is NOT extended)
        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _syncTimer.Tick += async (_, _) => await PollServerStateVersionAsync();

        // 1-second local Dual-TTL visual countdown & client-side auto-logout guard
        _ttlTicker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _ttlTicker.Tick += async (_, _) => await TickLocalTtlCountdownAsync();

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    // ==========================================================================
    // DIAGNOSTIC OVERLAY & UI PANEL SWITCHING HELPERS
    // ==========================================================================
    private void HandleDiagnosticTrace(string formattedLine)
    {
        Dispatcher.UIThread.Post(() =>
        {
            DebugLogText.Text += formattedLine + "\n";
            DebugScroll.ScrollToEnd();
        });
    }

    private void ShowOnlyPanel(Control activePanel)
    {
        LoadingPanel.IsVisible = ReferenceEquals(activePanel, LoadingPanel);
        ProfileSelectorPanel.IsVisible = ReferenceEquals(activePanel, ProfileSelectorPanel);
        BootstrapPanel.IsVisible = ReferenceEquals(activePanel, BootstrapPanel);
        SsoLoginPanel.IsVisible = ReferenceEquals(activePanel, SsoLoginPanel);
        PasswordResetPanel.IsVisible = ReferenceEquals(activePanel, PasswordResetPanel);
        ChangePasswordPanel.IsVisible = ReferenceEquals(activePanel, ChangePasswordPanel);
        WorkspacePanel.IsVisible = ReferenceEquals(activePanel, WorkspacePanel);
    }

    private void UpdateEndpointBadge(DaemonIpcResponse status)
    {
        if (!status.Success)
        {
            EndpointStatusText.Text = "DAEMON OFFLINE";
            EndpointStatusText.Foreground = Brush.Parse("#ef4444");
            EndpointStatusBadge.BorderBrush = Brush.Parse("#ef4444");
            return;
        }

        if (!status.IsMachineProvisioned)
        {
            EndpointStatusText.Text = "UNPROVISIONED";
            EndpointStatusText.Foreground = Brush.Parse("#f59e0b");
            EndpointStatusBadge.BorderBrush = Brush.Parse("#f59e0b");
            return;
        }

        string linkTag = status.IsTunnelActive ? "PINNED & UP" : "PINNED (STANDBY)";
        EndpointStatusText.Text = $"{linkTag} • {status.AssignedVpnIp}";
        EndpointStatusText.Foreground = Brush.Parse(status.IsTunnelActive ? "#10b981" : "#d4af37");
        EndpointStatusBadge.BorderBrush = Brush.Parse(status.IsTunnelActive ? "#10b981" : "#334155");
    }

    private void PopulateProfilesFromVault(DaemonIpcResponse vaultStatus)
    {
        _savedProfiles.Clear();
        foreach (EnrolledOperatorSummary op in vaultStatus.EnrolledOperators)
        {
            _savedProfiles.Add(new LocalProfileModel
            {
                Username = op.Username,
                FullName = string.IsNullOrWhiteSpace(op.FullName) ? op.Username : op.FullName,
                EnrolledAtDisplay = $"Enrolled {op.EnrolledAtUtc.ToLocalTime():yyyy-MM-dd}"
            });
        }
        BootstrapCancelBtn.IsVisible = _savedProfiles.Count > 0;
    }

    // ==========================================================================
    // INITIAL BOOT: QUERY PRIVILEGED DAEMON MACHINE VAULT
    // ==========================================================================
    // ==========================================================================
    // [LANDMARK START: SECTION_INITIAL_DAEMON_BOOT_CHECK]
    // INITIAL BOOT: QUERY PRIVILEGED DAEMON MACHINE VAULT
    // Guarded against unexpected exceptions so async void UI lifecycle handlers
    // never abort the Avalonia X11/Win32 dispatcher loop.
    // ==========================================================================
    private async void OnWindowLoaded(object? sender, RoutedEventArgs e) =>
        await InitialiseFromDaemonAsync();

    private async void OnRetryDaemonClicked(object? sender, RoutedEventArgs e) =>
        await InitialiseFromDaemonAsync();

    private async Task InitialiseFromDaemonAsync()
    {
        CtsDiagnostics.Trace("CTS-UI-BOOT", "Entering InitialiseFromDaemonAsync()...");
        ShowOnlyPanel(LoadingPanel);
        RetryDaemonBtn.IsVisible = false;
        LoadingProgressBar.IsVisible = true;
        LoadingStatusText.Text = "Querying Cel-Tech-Serv Privileged Daemon over local IPC...";

        DaemonIpcResponse status;
        try
        {
            status = await _api.GetVaultStatusAsync();
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Error("CTS-UI-BOOT", $"Unhandled exception querying Daemon vault status: {ex}");
            status = new DaemonIpcResponse
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }

        UpdateEndpointBadge(status);

        if (!status.Success)
        {
            CtsDiagnostics.Warn("CTS-UI-BOOT", $"Daemon unreachable: {status.ErrorMessage}");
            LoadingProgressBar.IsVisible = false;

            string startHint = OperatingSystem.IsWindows()
                ? "Start CTS.ZeroTrust.Daemon in an Administrator terminal, then click Retry."
                : "Start cts-zte-daemon (e.g. sudo rc-service cts-zte-daemon start), then click Retry.";

            LoadingStatusText.Text =
                $"Privileged Daemon is unreachable.\n{status.ErrorMessage}\n\n{startHint}";
            RetryDaemonBtn.IsVisible = true;
            return;
        }

        PopulateProfilesFromVault(status);

        if (status.IsMachineProvisioned && _savedProfiles.Count > 0)
        {
            CtsDiagnostics.Info("CTS-UI-BOOT", $"Machine vault locked to {status.LockedGatewayUrl} ({_savedProfiles.Count} operator(s)).");
            ShowOnlyPanel(ProfileSelectorPanel);
        }
        else
        {
            CtsDiagnostics.Info("CTS-UI-BOOT", "Machine vault unprovisioned. Entering .cai adoption ceremony.");
            ShowOnlyPanel(BootstrapPanel);
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_INITIAL_DAEMON_BOOT_CHECK]
    // ==========================================================================

    // ==========================================================================
    // MULTI-USER PROFILE SELECTION & .CAI ADOPTION CEREMONY
    // ==========================================================================
    private void OnAddNewProfileClicked(object? sender, RoutedEventArgs e)
    {
        BootstrapStatusText.IsVisible = false;
        BootstrapCancelBtn.IsVisible = _savedProfiles.Count > 0;
        ShowOnlyPanel(BootstrapPanel);
    }

    private void OnCancelBootstrapClicked(object? sender, RoutedEventArgs e)
    {
        PinInput.Text = string.Empty;
        BootstrapStatusText.IsVisible = false;
        if (_savedProfiles.Count > 0)
        {
            ShowOnlyPanel(ProfileSelectorPanel);
        }
    }

    private async void OnLocalProfileSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (SavedProfilesList.SelectedItem is not LocalProfileModel selected)
        {
            return;
        }

        string chosenUsername = selected.Username;
        SavedProfilesList.SelectedItem = null;

        ShowOnlyPanel(LoadingPanel);
        LoadingProgressBar.IsVisible = true;
        RetryDaemonBtn.IsVisible = false;
        LoadingStatusText.Text = $"Verifying WireGuard & mTLS 1.3 channel for @{chosenUsername}...";

        DaemonIpcResponse tunnelResp = await _api.EnsureTunnelUpAsync();
        UpdateEndpointBadge(tunnelResp);

        if (!tunnelResp.Success)
        {
            ShowOnlyPanel(ProfileSelectorPanel);
            SsoErrorText.Text = $"Tunnel activation failed: {tunnelResp.ErrorMessage}";
            SsoErrorText.IsVisible = true;
            ShowOnlyPanel(SsoLoginPanel);
            SsoUsername.Text = chosenUsername;
            return;
        }

        SsoUsername.Text = chosenUsername;
        SsoPassword.Text = string.Empty;
        SsoErrorText.IsVisible = false;
        ShowOnlyPanel(SsoLoginPanel);
        SsoPassword.Focus();
    }

    private async void OnSelectCaiFileClicked(object? sender, RoutedEventArgs e)
    {
        IStorageProvider? sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp == null)
        {
            return;
        }

        IStorageFolder? downloads = await sp.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Encrypted Cel-Tech-Serv .cai Vault File",
            AllowMultiple = false,
            SuggestedStartLocation = downloads,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("CTS Cryptographic Identity (.cai)") { Patterns = new[] { "*.cai" } },
                FilePickerFileTypes.All
            }
        });

        if (files.Count != 1)
        {
            return;
        }

        await using Stream stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        _pendingCaiBase64 = (await reader.ReadToEndAsync()).Trim();
        _pendingCaiLocalPath = files[0].TryGetLocalPath();

        SelectedCaiFileText.Text = $"Loaded: {files[0].Name} ({_pendingCaiBase64.Length} chars)";
        SelectedCaiFileText.Foreground = Brush.Parse("#10b981");
    }

    private async void OnBootstrapClicked(object? sender, RoutedEventArgs e)
    {
        string secret = PinInput.Text?.Trim() ?? string.Empty;
        string? displayName = BootstrapDisplayNameInput.Text?.Trim();

        if (string.IsNullOrWhiteSpace(_pendingCaiBase64))
        {
            BootstrapStatusText.Text = "Please select a .cai onboarding file first.";
            BootstrapStatusText.Foreground = Brush.Parse("#f87171");
            BootstrapStatusText.IsVisible = true;
            return;
        }

        if (!CtsValidate.IsValidSecretBounds(secret))
        {
            BootstrapStatusText.Text = "Unlock PIN or Master Password must be between 6 and 128 characters.";
            BootstrapStatusText.Foreground = Brush.Parse("#f87171");
            BootstrapStatusText.IsVisible = true;
            return;
        }

        BootstrapSubmitBtn.IsEnabled = false;
        SelectCaiBtn.IsEnabled = false;
        BootstrapStatusText.Text = "Unsealing Argon2id .cai & executing ECDSA P-256 CSR handover via Daemon...";
        BootstrapStatusText.Foreground = Brush.Parse("#d4af37");
        BootstrapStatusText.IsVisible = true;

        try
        {
            DaemonIpcResponse resp = await _api.AdoptCaiAsync(_pendingCaiBase64, secret, displayName);
            PinInput.Text = string.Empty;

            if (!resp.Success)
            {
                BootstrapStatusText.Text = resp.ErrorMessage ?? "Endpoint adoption failed.";
                BootstrapStatusText.Foreground = Brush.Parse("#f87171");
                return;
            }

            // Optionally zero-wipe & unlink the consumed .cai file from Downloads
            if (ScrubCaiCheckBox.IsChecked == true &&
                !string.IsNullOrEmpty(_pendingCaiLocalPath) &&
                File.Exists(_pendingCaiLocalPath))
            {
                try
                {
                    long len = new FileInfo(_pendingCaiLocalPath).Length;
                    byte[] zeros = new byte[Math.Max(len, 64)];
                    await File.WriteAllBytesAsync(_pendingCaiLocalPath, zeros);
                    File.Delete(_pendingCaiLocalPath);
                    CtsDiagnostics.Info("CTS-UI-SCRUB", $"Zero-wiped and deleted consumed .cai file at {_pendingCaiLocalPath}.");
                }
                catch (Exception ex)
                {
                    CtsDiagnostics.Warn("CTS-UI-SCRUB", $"Could not delete consumed .cai file: {ex.Message}");
                }
            }

            _pendingCaiBase64 = null;
            _pendingCaiLocalPath = null;
            SelectedCaiFileText.Text = "No .cai file selected";
            SelectedCaiFileText.Foreground = Brush.Parse("#94a3b8");
            BootstrapDisplayNameInput.Text = string.Empty;

            UpdateEndpointBadge(resp);
            PopulateProfilesFromVault(resp);

            string latestUser = resp.EnrolledOperators.LastOrDefault()?.Username ?? string.Empty;
            SsoUsername.Text = latestUser;
            SsoPassword.Text = string.Empty;
            SsoErrorText.IsVisible = false;

            ShowOnlyPanel(SsoLoginPanel);
            SsoPassword.Focus();
        }
        finally
        {
            BootstrapSubmitBtn.IsEnabled = true;
            SelectCaiBtn.IsEnabled = true;
        }
    }

    // ==========================================================================
    // mTLS 1.3 SSO LOGIN, PASSWORD ROTATION & SELF-SERVICE RESET
    // ==========================================================================
    private void OnSwitchProfileClicked(object? sender, RoutedEventArgs e)
    {
        SsoPassword.Text = string.Empty;
        SsoErrorText.IsVisible = false;
        ShowOnlyPanel(_savedProfiles.Count > 0 ? ProfileSelectorPanel : BootstrapPanel);
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_SSO_LOGIN_HANDLER]
    // Authenticates over mTLS 1.3, binds tenancy scope, loads SDUI & syncs avatar
    // ==========================================================================
    private async void OnSsoLoginClicked(object? sender, RoutedEventArgs e)
    {
        SsoErrorText.IsVisible = false;
        string user = SsoUsername.Text?.Trim() ?? string.Empty;
        string pass = SsoPassword.Text ?? string.Empty;
        SsoPassword.Text = string.Empty;

        if (!CtsValidate.IsValidUsername(user) || string.IsNullOrEmpty(pass))
        {
            SsoErrorText.Text = "Enter a valid operator username and password.";
            SsoErrorText.Foreground = Brush.Parse("#f87171");
            SsoErrorText.IsVisible = true;
            return;
        }

        SsoLoginBtn.IsEnabled = false;
        try
        {
            GatewayApiResult res = await _api.PostJsonAsync("/api/v1/auth/login", new { username = user, password = pass });
            if (!res.IsSuccess)
            {
                string err = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error")
                             ?? res.TransportError
                             ?? $"Authentication failed (HTTP {res.StatusCode}).";
                SsoErrorText.Text = err;
                SsoErrorText.Foreground = Brush.Parse("#f87171");
                SsoErrorText.IsVisible = true;
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(res.BodyText);
            JsonElement root = doc.RootElement;

            string token = root.GetProperty("token").GetString() ?? string.Empty;
            string userId = root.TryGetProperty("user_id", out JsonElement uidProp) ? uidProp.GetString() ?? user : user;
            string uname = root.TryGetProperty("user", out JsonElement uProp) ? uProp.GetString() ?? user : user;
            string role = root.TryGetProperty("role", out JsonElement rProp) ? rProp.GetString() ?? "User" : "User";
            string tenancyId = root.TryGetProperty("tenancy_id", out JsonElement tIdProp) ? tIdProp.GetString() ?? "root" : "root";
            string tenancyTier = root.TryGetProperty("tenancy_tier", out JsonElement tTierProp) ? tTierProp.GetString() ?? "ROOT" : "ROOT";
            bool isServerOwner = root.TryGetProperty("is_server_owner", out JsonElement soProp) && soProp.ValueKind == JsonValueKind.True;
            int idleTtl = root.TryGetProperty("idle_ttl_seconds", out JsonElement ttlProp) && ttlProp.TryGetInt32(out int t) ? t : 900;
            bool mustChange = root.TryGetProperty("must_change_password", out JsonElement mcProp) && mcProp.GetBoolean();

            _api.SetAuthenticatedSession(token, userId, uname, role, idleTtl, tenancyId, tenancyTier, isServerOwner);

            TopBarUsernameText.Text = $"@{uname} • {tenancyId}";
            TopBarAvatarInitials.Text = AvatarImageHelper.BuildInitials(uname);
            TopBarAvatarImage.Source = null;
            TopBarAvatarImage.IsVisible = false;
            TopBarAvatarInitials.IsVisible = true;
            OperatorProfileBtn.IsVisible = true;

            DisconnectBtn.IsVisible = true;
            TtlBadgeBorder.IsVisible = true;
            _ttlTicker.Start();
            _syncTimer.Start();

            if (mustChange)
            {
                CtsDiagnostics.Info("CTS-UI-AUTH", $"Operator @{uname} flagged for mandatory password rotation.");
                NewPasswordInput.Text = string.Empty;
                ConfirmPasswordInput.Text = string.Empty;
                PasswordErrorText.IsVisible = false;
                ShowOnlyPanel(ChangePasswordPanel);
            }
            else
            {
                await FetchAndRenderWorkspaceLauncherAsync();
            }

            _ = RefreshCurrentOperatorAvatarAsync();
        }
        catch (Exception ex)
        {
            SsoErrorText.Text = $"Login error: {ex.Message}";
            SsoErrorText.Foreground = Brush.Parse("#f87171");
            SsoErrorText.IsVisible = true;
        }
        finally
        {
            SsoLoginBtn.IsEnabled = true;
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_SSO_LOGIN_HANDLER]
    // ==========================================================================

    private async void OnChangePasswordClicked(object? sender, RoutedEventArgs e)
    {
        PasswordErrorText.IsVisible = false;
        string p1 = NewPasswordInput.Text ?? string.Empty;
        string p2 = ConfirmPasswordInput.Text ?? string.Empty;
        NewPasswordInput.Text = string.Empty;
        ConfirmPasswordInput.Text = string.Empty;

        if (p1.Length < 8 || p1.Length > 128)
        {
            PasswordErrorText.Text = "New password must be between 8 and 128 characters.";
            PasswordErrorText.IsVisible = true;
            return;
        }
        if (!string.Equals(p1, p2, StringComparison.Ordinal))
        {
            PasswordErrorText.Text = "Passwords do not match.";
            PasswordErrorText.IsVisible = true;
            return;
        }

        UpdatePasswordBtn.IsEnabled = false;
        try
        {
            string targetId = Uri.EscapeDataString(_api.CurrentUserId);
            GatewayApiResult res = await _api.PutJsonAsync($"/api/v1/users/{targetId}/password", new { new_password = p1 });
            if (res.IsSuccess)
            {
                await FetchAndRenderWorkspaceLauncherAsync();
            }
            else
            {
                PasswordErrorText.Text = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error")
                                         ?? "Server rejected password rotation.";
                PasswordErrorText.IsVisible = true;
            }
        }
        finally
        {
            UpdatePasswordBtn.IsEnabled = true;
        }
    }

    private void OnShowResetPanelClicked(object? sender, RoutedEventArgs e)
    {
        ResetIdentifierInput.Text = SsoUsername.Text;
        ResetUsernameInput.Text = SsoUsername.Text;
        ResetTokenInput.Text = string.Empty;
        ResetNewPasswordInput.Text = string.Empty;
        ResetStatusText.IsVisible = false;
        ShowOnlyPanel(PasswordResetPanel);
    }

    private void OnBackToLoginClicked(object? sender, RoutedEventArgs e) =>
        ShowOnlyPanel(SsoLoginPanel);

    private async void OnRequestResetTokenClicked(object? sender, RoutedEventArgs e)
    {
        string id = ResetIdentifierInput.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(id))
        {
            ResetStatusText.Text = "Enter your username or registered email address.";
            ResetStatusText.Foreground = Brush.Parse("#f87171");
            ResetStatusText.IsVisible = true;
            return;
        }

        RequestResetBtn.IsEnabled = false;
        try
        {
            GatewayApiResult res = await _api.PostJsonAsync("/api/v1/auth/request-reset", new { identifier = id });
            ResetStatusText.Text = res.IsSuccess
                ? "If the account is active, a 6-digit reset token has been dispatched to its email."
                : "Unable to contact password reset endpoint.";
            ResetStatusText.Foreground = Brush.Parse(res.IsSuccess ? "#10b981" : "#f87171");
            ResetStatusText.IsVisible = true;
        }
        finally
        {
            RequestResetBtn.IsEnabled = true;
        }
    }

    private async void OnConfirmResetClicked(object? sender, RoutedEventArgs e)
    {
        string uname = ResetUsernameInput.Text?.Trim() ?? string.Empty;
        string tok = ResetTokenInput.Text?.Trim() ?? string.Empty;
        string newPw = ResetNewPasswordInput.Text ?? string.Empty;
        ResetNewPasswordInput.Text = string.Empty;

        if (!CtsValidate.IsValidUsername(uname) || tok.Length != 6 || newPw.Length < 8 || newPw.Length > 128)
        {
            ResetStatusText.Text = "Provide a valid username, 6-digit token, and 8–128 char password.";
            ResetStatusText.Foreground = Brush.Parse("#f87171");
            ResetStatusText.IsVisible = true;
            return;
        }

        ConfirmResetBtn.IsEnabled = false;
        try
        {
            GatewayApiResult res = await _api.PostJsonAsync("/api/v1/auth/confirm-reset", new
            {
                username = uname,
                reset_token = tok,
                new_password = newPw
            });

            if (res.IsSuccess)
            {
                SsoUsername.Text = uname;
                SsoErrorText.Text = "Password reset complete. Sign in with your new password.";
                SsoErrorText.Foreground = Brush.Parse("#10b981");
                SsoErrorText.IsVisible = true;
                ShowOnlyPanel(SsoLoginPanel);
            }
            else
            {
                ResetStatusText.Text = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error")
                                       ?? "Invalid or expired reset token.";
                ResetStatusText.Foreground = Brush.Parse("#f87171");
                ResetStatusText.IsVisible = true;
            }
        }
        finally
        {
            ConfirmResetBtn.IsEnabled = true;
        }
    }

    // ==========================================================================
    // DUAL-TTL AUTO-LOGOUT, SILENT STATE POLLING & CLEAN SESSION WIPE
    // ==========================================================================
    private void HandleTtlHeaderUpdated(int ttlSeconds)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _remainingTtlSeconds = Math.Max(0, ttlSeconds);
            RenderTtlBadgeVisual();
        });
    }

    private async Task TickLocalTtlCountdownAsync()
    {
        if (!_api.IsAuthenticated)
        {
            return;
        }

        _remainingTtlSeconds = Math.Max(0, _remainingTtlSeconds - 1);
        RenderTtlBadgeVisual();

        if (_remainingTtlSeconds == 0)
        {
            await LockAndLogoutAsync("Session TTL expired due to inactivity. Auto-logout enforced.", notifyServer: true);
        }
    }

    private void RenderTtlBadgeVisual()
    {
        int mins = _remainingTtlSeconds / 60;
        int secs = _remainingTtlSeconds % 60;
        TtlCountdownText.Text = $"TTL {mins:D2}:{secs:D2}";

        string hex = _remainingTtlSeconds <= 30
            ? "#ef4444"
            : (_remainingTtlSeconds <= 120 ? "#f59e0b" : "#10b981");

        IBrush brush = Brush.Parse(hex);
        TtlCountdownText.Foreground = brush;
        TtlBadgeBorder.BorderBrush = brush;
    }

    private void HandleServerSessionTerminated(string reason)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await LockAndLogoutAsync(reason, notifyServer: false);
        });
    }

    private async void OnLogoutClicked(object? sender, RoutedEventArgs e) =>
        await LockAndLogoutAsync(reason: null, notifyServer: true);

    // ==========================================================================
    // [LANDMARK START: SECTION_ZERO_TRUST_LOGOUT_TEARDOWN]
    // Closes all multi-monitor tear-off tabs (preserving saved positions) & wipes RAM
    // ==========================================================================
    private async Task LockAndLogoutAsync(string? reason, bool notifyServer)
    {
        _syncTimer.Stop();
        _ttlTicker.Stop();
        _lastKnownStateVersion = 0;

        // Close every torn-off window across all monitors immediately on logout / TTL expiry
        _sduiRenderer.CloseAllFloatingWindowsForTeardown();
        CloseAllStandaloneAppWindows();
        _activeInlineAppId = string.Empty;


        if (notifyServer && _api.IsAuthenticated)
        {
            try
            {
                await _api.PostJsonAsync("/api/v1/auth/logout", new { });
            }
            catch { }
        }

        _api.ClearSession();
        _sduiRenderer.ResetRegistry();

        DynamicWorkspaceAppContainer.Content = null;
        DynamicWorkspaceAppContainer.IsVisible = false;
        SduiAppContainer.Children.Clear();
        SduiLauncherScroll.IsVisible = true;

        TopBarAvatarImage.Source = null;
        TopBarAvatarImage.IsVisible = false;
        TopBarAvatarInitials.IsVisible = true;
        OperatorProfileBtn.IsVisible = false;

        CloseAppBtn.IsVisible = false;
        DisconnectBtn.IsVisible = false;
        TtlBadgeBorder.IsVisible = false;
        WorkspaceHeaderTitle.Text = "Cel-Tech-Serv Pty Ltd";

        if (!string.IsNullOrWhiteSpace(reason))
        {
            SsoErrorText.Text = reason;
            SsoErrorText.Foreground = Brush.Parse("#f87171");
            SsoErrorText.IsVisible = true;
        }
        else
        {
            SsoErrorText.IsVisible = false;
        }

        ShowOnlyPanel(SsoLoginPanel);
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_ZERO_TRUST_LOGOUT_TEARDOWN]
    // ==========================================================================

    private async Task PollServerStateVersionAsync()
    {
        if (!_api.IsAuthenticated || _statePollInFlight)
        {
            return;
        }

        _statePollInFlight = true;
        try
        {
            GatewayApiResult res = await _api.GetAsync("/api/v1/state", silentPoll: true);
            if (!res.IsSuccess)
            {
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(res.BodyText);
            if (!doc.RootElement.TryGetProperty("state_version", out JsonElement verProp))
            {
                return;
            }

            ulong serverVer = verProp.GetUInt64();
            if (_lastKnownStateVersion == 0 || _adoptNextStateVersionSilently)
            {
                _adoptNextStateVersionSilently = false;
                _lastKnownStateVersion = serverVer;
                return;
            }

            if (serverVer > _lastKnownStateVersion)
            {
                CtsDiagnostics.Info("CTS-UI-SYNC", $"Backend state_version advanced ({_lastKnownStateVersion} -> {serverVer}). Synchronising...");
                _lastKnownStateVersion = serverVer;

                if (WorkspacePanel.IsVisible)
                {
                    if (DynamicWorkspaceAppContainer.IsVisible)
                    {
                        await _sduiRenderer.RefreshAllComponentsAsync();
                    }
                    else
                    {
                        await FetchAndRenderWorkspaceLauncherAsync();
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            _statePollInFlight = false;
        }
    }

    // ==========================================================================
    // UNIVERSAL SDUI WORKSPACE LAUNCHER & DYNAMIC APP MOUNTING
    // ==========================================================================
    private async Task FetchAndRenderWorkspaceLauncherAsync()
    {
        GatewayApiResult res = await _api.GetAsync("/api/v1/sdui/dashboard", silentPoll: false);
        if (!res.IsSuccess)
        {
            CtsDiagnostics.Error("CTS-SDUI", $"Failed loading SDUI dashboard (HTTP {res.StatusCode}).");
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(res.BodyText);
        JsonElement root = doc.RootElement;

        if (root.TryGetProperty("branding", out JsonElement branding) &&
            branding.TryGetProperty("subtitle", out JsonElement subProp))
        {
            _workspaceTitle = subProp.GetString() ?? "Zero Trust Workspace";
        }

        WorkspaceHeaderTitle.Text = $"Cel-Tech-Serv Pty Ltd — {_workspaceTitle}";

        var appGrid = new UniformGrid { Columns = 2, ColumnSpacing = 16, RowSpacing = 16 };
        int visibleApps = 0;

        if (root.TryGetProperty("apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement app in apps.EnumerateArray())
            {
                string appTitle = app.TryGetProperty("title", out JsonElement t)
                    ? t.GetString() ?? "Sovereign Module"
                    : (app.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "Sovereign Module" : "Sovereign Module");

                string appId = app.TryGetProperty("app_id", out JsonElement idProp) ? idProp.GetString() ?? "" : "";
                JsonElement clonedApp = app.Clone();

                var cardStack = new StackPanel { Spacing = 8 };
                cardStack.Children.Add(new TextBlock
                {
                    Text = appTitle,
                    FontSize = 18,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#f8fafc"),
                    TextWrapping = TextWrapping.Wrap
                });
                cardStack.Children.Add(new TextBlock
                {
                    Text = $"Module ID: {appId}  •  Cel-Tech-Serv Master SDUI",
                    FontSize = 11,
                    FontFamily = new FontFamily("Consolas, Monospace"),
                    Foreground = Brush.Parse("#d4af37")
                });

                var tileBtn = new Button
                {
                    Content = cardStack,
                    Background = Brush.Parse("#1e293b"),
                    BorderBrush = Brush.Parse("#334155"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(24),
                    MinHeight = 130,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    VerticalContentAlignment = VerticalAlignment.Center
                };

                // [LANDMARK START: SECTION_APP_LAUNCH_MULTIMON_AND_SELF_AVATAR]
                tileBtn.Click += (_, _) =>
                {
                    if (clonedApp.TryGetProperty("layout", out JsonElement layoutNode) &&
                        layoutNode.ValueKind == JsonValueKind.Object)
                    {
                        string launchMode = clonedApp.TryGetProperty("launch_mode", out JsonElement lm) && lm.ValueKind == JsonValueKind.String
                            ? lm.GetString() ?? string.Empty
                            : string.Empty;

                        if (launchMode.Equals("window", StringComparison.OrdinalIgnoreCase))
                        {
                            OpenStandaloneAppWindow(appId, appTitle, layoutNode);
                        }
                        else
                        {
                            OpenSduiApplication(appId, appTitle, layoutNode);
                        }
                    }
                };

                appGrid.Children.Add(tileBtn);
                visibleApps++;
            }
        }

        SduiAppContainer.Children.Clear();
        if (visibleApps == 0)
        {
            SduiAppContainer.Children.Add(new Border
            {
                Background = Brush.Parse("#1e293b"),
                BorderBrush = Brush.Parse("#334155"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(24),
                Child = new TextBlock
                {
                    Text = "No active SDUI modules are currently assigned to your role or running on the App Registry.",
                    Foreground = Brush.Parse("#94a3b8"),
                    TextAlignment = TextAlignment.Center
                }
            });
        }
        else
        {
            SduiAppContainer.Children.Add(appGrid);
        }

        DynamicWorkspaceAppContainer.Content = null;
        DynamicWorkspaceAppContainer.IsVisible = false;
        SduiLauncherScroll.IsVisible = true;
        CloseAppBtn.IsVisible = false;
        _activeInlineAppId = string.Empty;

        ShowOnlyPanel(WorkspacePanel);
    }

    private void OpenStandaloneAppWindow(string appId, string appTitle, JsonElement layoutNode)
    {
        string effectiveId = string.IsNullOrWhiteSpace(appId) ? appTitle : appId;
        SduiStandaloneAppWindow? existing = _standaloneAppWindows.FirstOrDefault(w =>
            w.AppId.Equals(effectiveId, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Activate();
            return;
        }

        var win = new SduiStandaloneAppWindow(this, _api, effectiveId, appTitle, layoutNode);
        win.Closed += (_, _) => _standaloneAppWindows.Remove(win);
        _standaloneAppWindows.Add(win);
        win.Show();
    }

    private void CloseAllStandaloneAppWindows()
    {
        foreach (SduiStandaloneAppWindow win in _standaloneAppWindows.ToList())
        {
            win.CloseForTeardown();
        }
        _standaloneAppWindows.Clear();
    }

    private void OpenSduiApplication(string appId, string appTitle, JsonElement layoutNode)
    {
        _sduiRenderer.CloseAllFloatingWindowsForTeardown();
        _sduiRenderer.ResetRegistry();

        string effectiveId = string.IsNullOrWhiteSpace(appId) ? appTitle : appId;
        _activeInlineAppId = effectiveId;
        _sduiRenderer.SetActiveApplicationContext(effectiveId, appTitle);

        Control renderedLayout = _sduiRenderer.RenderComponent(layoutNode);
        DynamicWorkspaceAppContainer.Content = renderedLayout;

        SduiLauncherScroll.IsVisible = false;
        DynamicWorkspaceAppContainer.IsVisible = true;
        CloseAppBtn.IsVisible = true;
        WorkspaceHeaderTitle.Text = $"Cel-Tech-Serv Pty Ltd — {appTitle}";

        // Automatically undock any tabs saved to active secondary monitors
        Dispatcher.UIThread.Post(() => _sduiRenderer.RestoreSavedFloatingTabsForActiveApp());
    }

    // Allows the Live Layout Designer Window's Publish button to hot-reload the active app without a duplicate _syncTimer pass
    public async Task NotifyExternalLayoutPublishedAsync()
    {
        _adoptNextStateVersionSilently = true;
        await ReloadActiveInlineApplicationLayoutAsync();
    }

    private async Task ReloadActiveInlineApplicationLayoutAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeInlineAppId) || !DynamicWorkspaceAppContainer.IsVisible)
        {
            await FetchAndRenderWorkspaceLauncherAsync();
            return;
        }

        string targetAppId = _activeInlineAppId;
        GatewayApiResult res = await _api.GetAsync("/api/v1/sdui/dashboard", silentPoll: false);
        if (!res.IsSuccess)
        {
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(res.BodyText);
        if (doc.RootElement.TryGetProperty("apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement app in apps.EnumerateArray())
            {
                string id = app.TryGetProperty("app_id", out JsonElement idProp) ? idProp.GetString() ?? "" : "";
                if (id.Equals(targetAppId, StringComparison.OrdinalIgnoreCase) &&
                    app.TryGetProperty("layout", out JsonElement layoutNode) &&
                    layoutNode.ValueKind == JsonValueKind.Object)
                {
                    string title = app.TryGetProperty("title", out JsonElement t) ? t.GetString() ?? id : id;
                    OpenSduiApplication(id, title, layoutNode.Clone());
                    CtsDiagnostics.Info("CTS-SDUI", $"Hot-reloaded live SDUI layout manifest for '{id}' (F5).");
                    return;
                }
            }
        }
    }

    private async void OnCloseAppClicked(object? sender, RoutedEventArgs e)
    {
        _sduiRenderer.CloseAllFloatingWindowsForTeardown();
        _sduiRenderer.ResetRegistry();
        _activeInlineAppId = string.Empty;
        DynamicWorkspaceAppContainer.Content = null;
        DynamicWorkspaceAppContainer.IsVisible = false;
        SduiLauncherScroll.IsVisible = true;
        CloseAppBtn.IsVisible = false;
        WorkspaceHeaderTitle.Text = $"Cel-Tech-Serv Pty Ltd — {_workspaceTitle}";

        await FetchAndRenderWorkspaceLauncherAsync();
    }

    // ==========================================================================
    // SELF-SERVICE TOP-BAR OPERATOR AVATAR LOADER & UPLOADER
    // ==========================================================================
    private async Task RefreshCurrentOperatorAvatarAsync()
    {
        if (!_api.IsAuthenticated || string.IsNullOrWhiteSpace(_api.CurrentUserId))
        {
            return;
        }

        string targetId = Uri.EscapeDataString(_api.CurrentUserId);
        GatewayApiResult res = await _api.GetAsync($"/api/v1/users/{targetId}/avatar", silentPoll: true);
        if (!res.IsSuccess || res.RawBytes.Length == 0)
        {
            return;
        }

        try
        {
            using var ms = new MemoryStream(res.RawBytes);
            var bmp = new Bitmap(ms);
            HandleOperatorAvatarUpdated(_api.CurrentUserId, bmp);
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-UI-AVATAR", $"Failed decoding current operator avatar: {ex.Message}");
        }
    }

    private void HandleOperatorAvatarUpdated(string updatedUserId, Bitmap avatarBitmap)
    {
        Dispatcher.UIThread.Post(() =>
        {
            bool isSelf = string.Equals(updatedUserId, _api.CurrentUserId, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(updatedUserId, _api.CurrentUsername, StringComparison.OrdinalIgnoreCase);

            if (!isSelf)
            {
                return;
            }

            TopBarAvatarImage.Source = avatarBitmap;
            TopBarAvatarImage.IsVisible = true;
            TopBarAvatarInitials.IsVisible = false;

            LocalProfileModel? card = _savedProfiles.FirstOrDefault(p =>
                p.Username.Equals(_api.CurrentUsername, StringComparison.OrdinalIgnoreCase));
            if (card != null)
            {
                card.LocalAvatar = avatarBitmap;
            }
        });
    }

    private async void OnOperatorProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (!_api.IsAuthenticated)
        {
            return;
        }

        IStorageProvider? sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp == null)
        {
            return;
        }

        var picked = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Select Avatar for @{_api.CurrentUsername}",
            AllowMultiple = false,
            FileTypeFilter = new[] { AvatarImageHelper.AvatarFilePickerFilter, FilePickerFileTypes.ImageAll }
        });

        if (picked.Count != 1)
        {
            return;
        }

        OperatorProfileBtn.IsEnabled = false;
        try
        {
            NormalisedAvatarPayload norm = await AvatarImageHelper.LoadAndNormaliseAvatarAsync(picked[0]);
            if (!norm.Success || norm.Bytes.Length == 0)
            {
                CtsDiagnostics.Warn("CTS-UI-AVATAR", norm.ErrorMessage ?? "Avatar validation failed.");
                return;
            }

            string targetId = Uri.EscapeDataString(_api.CurrentUserId);
            GatewayApiResult up = await _api.PostBinaryAsync(
                $"/api/v1/users/{targetId}/avatar",
                norm.Bytes,
                norm.ContentType);

            if (up.IsSuccess && norm.PreviewBitmap != null)
            {
                CtsDiagnostics.Info("CTS-UI-AVATAR", $"Updated self-service avatar ({norm.Bytes.Length} bytes, {norm.ContentType}).");
                HandleOperatorAvatarUpdated(_api.CurrentUserId, norm.PreviewBitmap);
            }
            else
            {
                string err = DaemonGatewayClient.ExtractJsonField(up.BodyText, "error")
                             ?? up.TransportError
                             ?? $"HTTP {up.StatusCode}";
                CtsDiagnostics.Error("CTS-UI-AVATAR", $"Self-service avatar upload rejected: {err}");
            }
        }
        finally
        {
            OperatorProfileBtn.IsEnabled = true;
        }
    }

    // ==========================================================================
    // F12 DIAGNOSTIC CONSOLE, F5 LAYOUT HOT-RELOAD & WINDOW LIFECYCLE
    // ==========================================================================
    public async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F12)
        {
            e.Handled = true;
            CtsDiagnosticWindow.Toggle(sender as Window ?? this);
        }
        else if (e.Key == Key.F5 && _api.IsAuthenticated && WorkspacePanel.IsVisible)
        {
            await ReloadActiveInlineApplicationLayoutAsync();
        }
    }

    public void OnClearLogsClicked(object? sender, RoutedEventArgs e) =>
        DebugLogText.Text = string.Empty;

    public async void OnCopyLogsClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(DebugLogText.Text))
        {
            return;
        }

        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(DebugLogText.Text);
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _syncTimer.Stop();
        _ttlTicker.Stop();
        _sduiRenderer.CloseAllFloatingWindowsForTeardown();
        CloseAllStandaloneAppWindows();
        CtsDiagnosticWindow.ShutdownForExit();
        CtsDiagnostics.OnLogEmitted -= HandleDiagnosticTrace;
        _api.ClearSession();
    }
    // [LANDMARK END: SECTION_APP_LAUNCH_MULTIMON_AND_SELF_AVATAR]
}
