using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace PhoneBox.WindowsPhone81
{
    public sealed partial class MainPage : Page
    {
        private readonly PhoneBoxClient _client;
        private readonly DispatcherTimer _pollTimer;
        private PairingLink _pendingLink;
        private PairingLink _activePairLink;
        private CancellationTokenSource _lifetime;
        private bool _pageActive;
        private bool _lifecycleSubscribed;
        private bool _credentialsClearedSinceForeground;
        private long _uiGeneration;
        private long _refreshGeneration;
        private long _nextRefreshRequestId;
        private long _activeRefreshRequestId;

        public MainPage()
        {
            InitializeComponent();
            _client = new PhoneBoxClient();
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _pollTimer.Tick += PollTimer_Tick;
            SetUnpairedMetrics();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            SubscribeLifecycle();
            _pageActive = true;
            EnsureLifetime();
            if (_client.IsPaired)
                StartPolling();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            StopAndClear("已離開頁面，安全連線資料已清除。");
            UnsubscribeLifecycle();
            base.OnNavigatedFrom(e);
        }

        private void PairButton_Click(object sender, RoutedEventArgs e)
        {
            ClearPendingLink();
            PairingUriTextBox.Text = String.Empty;
            PairConfirmationText.Text = String.Empty;
            PairConfirmationText.Visibility = Visibility.Collapsed;
            ConfirmPairButton.Visibility = Visibility.Collapsed;
            PairingPanel.Visibility = Visibility.Visible;
            FeedbackText.Text = "配對連結只會在手機記憶體中暫存。";
            PairingUriTextBox.Focus(FocusState.Programmatic);
        }

        private void ReadPairingLinkButton_Click(object sender, RoutedEventArgs e)
        {
            string rawLink = PairingUriTextBox.Text;
            PairingUriTextBox.Text = String.Empty;
            ClearPendingLink();
            try
            {
                _pendingLink = PairingLink.Parse(rawLink);
                PairConfirmationText.Text = "電腦：" + _pendingLink.Pc + "\n請確認指紋開頭與桌機畫面相同：" + _pendingLink.CheckCode;
                PairConfirmationText.Visibility = Visibility.Visible;
                ConfirmPairButton.Visibility = Visibility.Visible;
                FeedbackText.Text = "確認電腦名稱與指紋後才會傳送一次性配對碼。";
            }
            catch (FormatException ex)
            {
                PairConfirmationText.Text = ex.Message;
                PairConfirmationText.Visibility = Visibility.Visible;
                ConfirmPairButton.Visibility = Visibility.Collapsed;
                FeedbackText.Text = "無法讀取配對連結。";
            }
            catch
            {
                PairConfirmationText.Text = "無法讀取配對連結。";
                PairConfirmationText.Visibility = Visibility.Visible;
                ConfirmPairButton.Visibility = Visibility.Collapsed;
                FeedbackText.Text = "請確認貼上的內容完整。";
            }
        }

        private async void ConfirmPairButton_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingLink == null || !_pageActive)
                return;

            PairingLink link = _pendingLink;
            _pendingLink = null;
            _activePairLink = link;
            // Re-pairing begins a new trust decision. Do not keep an old bearer token if this attempt fails.
            long pairUiGeneration = BeginRePair();
            CancellationToken pairToken = _lifetime.Token;
            SetUnpairedMetrics();
            ConfirmPairButton.IsEnabled = false;
            ReadPairingLinkButton.IsEnabled = false;
            CancelPairButton.IsEnabled = false;
            PairButton.IsEnabled = false;
            FeedbackText.Text = "正在驗證桌機憑證並配對…";
            ConnectionStateText.Text = "正在安全連線";
            try
            {
                PhoneBoxClient.PairResult result = await _client.PairAsync(link, pairToken);
                if (!IsCurrentPairContinuation(pairUiGeneration, pairToken)) return;
                switch (result)
                {
                    case PhoneBoxClient.PairResult.Paired:
                        PairingPanel.Visibility = Visibility.Collapsed;
                        ConnectionStateText.Text = _client.PcName + " · 已配對";
                        FeedbackText.Text = "安全配對完成，狀態每 3 秒更新。";
                        await StartPollingAsync(pairUiGeneration, pairToken);
                        break;
                    case PhoneBoxClient.PairResult.Refused:
                        ShowPairFailure("配對碼已失效、用過或輸入錯誤。請在桌機產生新的 QR 碼。");
                        break;
                    case PhoneBoxClient.PairResult.PinMismatch:
                        ShowPairFailure("憑證指紋不符；手機沒有傳送配對碼。請重新確認桌機與 QR 碼。");
                        break;
                    case PhoneBoxClient.PairResult.CertificateValidationFailed:
                        ShowPairFailure("憑證驗證失敗；手機沒有傳送配對碼。請檢查手機時間與桌機憑證有效性。");
                        break;
                    case PhoneBoxClient.PairResult.InvalidPairingData:
                        ShowPairFailure("配對連結的憑證指紋格式無效。請在桌機重新產生 QR 碼。");
                        break;
                    case PhoneBoxClient.PairResult.InvalidResponse:
                        ShowPairFailure("桌機回覆無法驗證，安全配對已中止。");
                        break;
                    case PhoneBoxClient.PairResult.Unreachable:
                        ShowPairFailure("找不到桌機。請確認同一 Wi-Fi 網路及 PhoneBox 的 Wi-Fi 配對已啟用。");
                        break;
                    default:
                        ShowPairFailure("配對沒有完成。請回到桌機產生新的 QR 碼後再試。");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentPairContinuation(pairUiGeneration, pairToken))
                    ShowPairFailure("連線已取消。請重新產生配對 QR 碼。");
            }
            catch
            {
                if (IsCurrentPairContinuation(pairUiGeneration, pairToken))
                    ShowPairFailure("安全連線失敗。請確認網路，並重新產生配對 QR 碼。");
            }
            finally
            {
                ClearActivePairLink(link);
                if (IsCurrentPairContinuation(pairUiGeneration, pairToken))
                {
                    ConfirmPairButton.IsEnabled = true;
                    ReadPairingLinkButton.IsEnabled = true;
                    CancelPairButton.IsEnabled = true;
                    PairButton.IsEnabled = true;
                }
            }
        }

        private void CancelPairButton_Click(object sender, RoutedEventArgs e)
        {
            ClearPendingLink();
            PairingUriTextBox.Text = String.Empty;
            PairingPanel.Visibility = Visibility.Collapsed;
            PairConfirmationText.Text = String.Empty;
            PairConfirmationText.Visibility = Visibility.Collapsed;
            ConfirmPairButton.Visibility = Visibility.Collapsed;
            FeedbackText.Text = _client.IsPaired ? "取消配對操作；原連線仍在記憶體中。" : "尚未配對。";
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshAsync();
        }

        private async void PollTimer_Tick(object sender, object e)
        {
            await RefreshAsync();
        }

        private async Task RefreshAsync()
        {
            if (!_pageActive || !_client.IsPaired || _activeRefreshRequestId != 0)
                return;
            EnsureLifetime();
            long uiGeneration = _uiGeneration;
            long refreshGeneration = _refreshGeneration;
            long requestId;
            unchecked { requestId = ++_nextRefreshRequestId; }
            if (requestId == 0)
            {
                unchecked { requestId = ++_nextRefreshRequestId; }
            }
            CancellationToken refreshToken = _lifetime.Token;
            _activeRefreshRequestId = requestId;
            try
            {
                PcMetrics metrics = await _client.ReadStateAsync(refreshToken);
                if (!IsCurrentRefreshContinuation(uiGeneration, refreshGeneration, requestId, refreshToken)) return;
                Render(metrics);
                ConnectionStateText.Text = _client.PcName + " · 已連線";
                FeedbackText.Text = "PhoneBox 狀態已更新。";
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentRefreshContinuation(uiGeneration, refreshGeneration, requestId, refreshToken)) return;
                SetUnpairedMetrics();
                ConnectionStateText.Text = _client.IsPaired ? _client.PcName + " · 連線逾時" : "需要重新配對";
                FeedbackText.Text = _client.IsPaired ? "狀態讀取逾時，請稍後重試。" : "安全連線已中止，請重新配對。";
            }
            catch
            {
                if (!IsCurrentRefreshContinuation(uiGeneration, refreshGeneration, requestId, refreshToken)) return;
                SetUnpairedMetrics();
                if (_client.IsPaired)
                {
                    ConnectionStateText.Text = _client.PcName + " · 暫時無法連線";
                    FeedbackText.Text = "無法讀取目前狀態；請確認桌機代理與 Wi-Fi。";
                }
                else
                {
                    ConnectionStateText.Text = "需要重新配對";
                    FeedbackText.Text = "安全憑證或配對狀態已變更，請重新配對。";
                    _pollTimer.Stop();
                }
            }
            finally
            {
                if (IsCurrentRefreshContinuation(uiGeneration, refreshGeneration, requestId, refreshToken))
                    _activeRefreshRequestId = 0;
            }
        }

        private async void StartPolling()
        {
            EnsureLifetime();
            long expectedUiGeneration = _uiGeneration;
            CancellationToken expectedToken = _lifetime.Token;
            try
            {
                await StartPollingAsync(expectedUiGeneration, expectedToken);
            }
            catch (OperationCanceledException)
            {
                // Lifecycle cancellation is expected and has already invalidated this continuation.
            }
            catch
            {
                if (IsCurrentPageContinuation(expectedUiGeneration, expectedToken))
                {
                    ConnectionStateText.Text = _client.IsPaired ? _client.PcName + " · 暫時無法連線" : "需要重新配對";
                    FeedbackText.Text = _client.IsPaired
                        ? "無法啟動狀態更新；請稍後重試。"
                        : "安全連線已中止，請重新配對。";
                }
            }
        }

        private async Task StartPollingAsync(long expectedUiGeneration, CancellationToken expectedToken)
        {
            if (!IsCurrentPageContinuation(expectedUiGeneration, expectedToken) || !_client.IsPaired) return;
            await RefreshAsync();
            if (!IsCurrentPageContinuation(expectedUiGeneration, expectedToken) || !_client.IsPaired) return;
            _pollTimer.Start();
        }

        private void Render(PcMetrics metrics)
        {
            CpuValueText.Text = PhoneBoxFormats.Number(metrics.Cpu, "%");
            CpuDetailText.Text = String.IsNullOrWhiteSpace(metrics.CpuName) ? "CPU 使用率" : metrics.CpuName;

            MemoryValueText.Text = PhoneBoxFormats.Memory(metrics.RamUsedGb, metrics.RamTotalGb);
            MemoryDetailText.Text = "已使用 / 總容量";

            if (metrics.Gpu == null)
            {
                GpuValueText.Text = "—";
                GpuDetailText.Text = "沒有可用的 GPU 資料";
            }
            else
            {
                GpuValueText.Text = PhoneBoxFormats.Number(metrics.Gpu.Util, "%");
                string gpuName = String.IsNullOrWhiteSpace(metrics.Gpu.Name) ? "GPU" : metrics.Gpu.Name;
                GpuDetailText.Text = metrics.Gpu.Temp.HasValue
                    ? gpuName + " · " + PhoneBoxFormats.Number(metrics.Gpu.Temp, "°C")
                    : gpuName + " · 溫度未提供";
            }

            NetworkValueText.Text = "↓ " + PhoneBoxFormats.Rate(metrics.NetDownBps);
            NetworkDetailText.Text = "↑ " + PhoneBoxFormats.Rate(metrics.NetUpBps);
        }

        private void SetUnpairedMetrics()
        {
            CpuValueText.Text = "—";
            CpuDetailText.Text = "等待桌機代理";
            MemoryValueText.Text = "—";
            MemoryDetailText.Text = "等待桌機代理";
            GpuValueText.Text = "—";
            GpuDetailText.Text = "等待桌機代理";
            NetworkValueText.Text = "—";
            NetworkDetailText.Text = "等待桌機代理";
        }

        private void ShowPairFailure(string message)
        {
            ConnectionStateText.Text = "尚未配對";
            FeedbackText.Text = message;
            PairingPanel.Visibility = Visibility.Visible;
            PairConfirmationText.Text = message;
            PairConfirmationText.Visibility = Visibility.Visible;
            ConfirmPairButton.Visibility = Visibility.Collapsed;
            SetUnpairedMetrics();
        }

        private long BeginRePair()
        {
            _pollTimer.Stop();
            InvalidateAsyncUi();
            CancelLifetime();
            _lifetime = new CancellationTokenSource();
            _client.Clear();
            return _uiGeneration;
        }

        private void EnsureLifetime()
        {
            if (_lifetime == null || _lifetime.IsCancellationRequested)
            {
                if (_lifetime != null) _lifetime.Dispose();
                _lifetime = new CancellationTokenSource();
            }
        }

        private void CancelLifetime()
        {
            if (_lifetime == null) return;
            _lifetime.Cancel();
            _lifetime.Dispose();
            _lifetime = null;
        }

        private void InvalidateAsyncUi()
        {
            unchecked
            {
                _uiGeneration++;
                _refreshGeneration++;
            }
            _activeRefreshRequestId = 0;
        }

        private bool IsCurrentPairContinuation(long uiGeneration, CancellationToken token)
        {
            return _pageActive && _uiGeneration == uiGeneration && !token.IsCancellationRequested;
        }

        private bool IsCurrentPageContinuation(long uiGeneration, CancellationToken token)
        {
            return _pageActive && _uiGeneration == uiGeneration && !token.IsCancellationRequested &&
                _lifetime != null && _lifetime.Token == token;
        }

        private bool IsCurrentRefreshContinuation(long uiGeneration, long refreshGeneration, long requestId,
            CancellationToken token)
        {
            return _pageActive && _uiGeneration == uiGeneration && _refreshGeneration == refreshGeneration &&
                _activeRefreshRequestId == requestId && !token.IsCancellationRequested;
        }

        private void App_SecurityStateResetRequested(object sender, EventArgs e)
        {
            _credentialsClearedSinceForeground |= StopAndClear("應用程式進入背景時已清除安全連線資料，返回後需重新配對。");
        }

        private void Window_VisibilityChanged(object sender, VisibilityChangedEventArgs e)
        {
            if (!e.Visible)
            {
                _credentialsClearedSinceForeground |= StopAndClear("應用程式失去前景時已清除安全連線資料，返回後需重新配對。");
                return;
            }

            if (_pageActive && _client.IsPaired) return;

            _pageActive = true;
            EnsureLifetime();
            bool credentialsWereCleared = _credentialsClearedSinceForeground;
            _credentialsClearedSinceForeground = false;
            ConnectionStateText.Text = credentialsWereCleared ? "需要重新配對" : "尚未配對";
            FeedbackText.Text = credentialsWereCleared
                ? "背景期間的配對憑證已清除。"
                : "尚未配對 PhoneBox 桌機代理。";
            SetUnpairedMetrics();
        }

        private void SubscribeLifecycle()
        {
            if (_lifecycleSubscribed) return;
            App.SecurityStateResetRequested += App_SecurityStateResetRequested;
            Window.Current.VisibilityChanged += Window_VisibilityChanged;
            _lifecycleSubscribed = true;
        }

        private void UnsubscribeLifecycle()
        {
            if (!_lifecycleSubscribed) return;
            App.SecurityStateResetRequested -= App_SecurityStateResetRequested;
            Window.Current.VisibilityChanged -= Window_VisibilityChanged;
            _lifecycleSubscribed = false;
        }

        private bool StopAndClear(string message)
        {
            bool hadCredentials = _client.IsPaired ||
                (_pendingLink != null && !String.IsNullOrEmpty(_pendingLink.Code)) ||
                (_activePairLink != null && !String.IsNullOrEmpty(_activePairLink.Code));
            _pageActive = false;
            _pollTimer.Stop();
            InvalidateAsyncUi();
            CancelLifetime();
            _client.Clear();
            ClearPendingLink();
            ClearActivePairLink(null);
            ResetPairingUi();
            SetUnpairedMetrics();
            ConnectionStateText.Text = hadCredentials ? "需要重新配對" : "尚未配對";
            FeedbackText.Text = hadCredentials ? message : "尚未配對 PhoneBox 桌機代理。";
            return hadCredentials;
        }

        private void ClearPendingLink()
        {
            if (_pendingLink != null) _pendingLink.ClearCode();
            _pendingLink = null;
        }

        private void ClearActivePairLink(PairingLink expectedLink)
        {
            if (expectedLink != null && !Object.ReferenceEquals(_activePairLink, expectedLink))
            {
                expectedLink.ClearCode();
                return;
            }
            if (_activePairLink != null) _activePairLink.ClearCode();
            _activePairLink = null;
        }

        private void ResetPairingUi()
        {
            PairingUriTextBox.Text = String.Empty;
            PairingPanel.Visibility = Visibility.Collapsed;
            PairConfirmationText.Text = String.Empty;
            PairConfirmationText.Visibility = Visibility.Collapsed;
            ConfirmPairButton.Visibility = Visibility.Collapsed;
            ConfirmPairButton.IsEnabled = true;
            ReadPairingLinkButton.IsEnabled = true;
            CancelPairButton.IsEnabled = true;
            PairButton.IsEnabled = true;
        }
    }
}
