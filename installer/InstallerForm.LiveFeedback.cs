using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using BrBrDbTelemetry.LiveFeedback;

namespace BrBrDbTelemetry
{
    public partial class InstallerForm
    {
        private static readonly Color ColorInfo = Color.FromArgb(137, 180, 250);

        // Header Mode Selector
        private Button btnModeSettings;
        private Button btnModeLiveFeedback;
        private string activeAppMode = "settings";

        // Live Feedback Panel & Controls
        private Panel pnlLiveFeedback;
        private CheckBox chkLfEnabled;
        private TextBox txtLfPort;
        private FlatButton btnLfApplyPort;
        private FlatButton btnLfCopyObs;
        private FlatButton btnLfPreviewOverlay;
        private FlatButton btnLfResetBenchmarks;
        private TrackBar trkLfVolume;
        private Label lblLfVolumeValue;
        private NumericUpDown numLfMaxLoss;

        private Label lblLfListen;
        private Label lblLfGaze;
        private Label lblLfSession;
        private Label lblLfTrack;

        private Label lblLfHeroTurn;
        private Label lblLfHeroDetail;
        private Label lblLfHeroDelta;
        private DoubleBufferedListView lvLfTurns;

        private System.Windows.Forms.Timer timerLiveFeedbackUi;
        private bool _lfUiReady;
        private bool _suppressLfControlEvents;
        private LiveFeedbackConfig _lfConfig;
        private AudioCuePlayer _lfAudio;
        private LiveFeedbackController _lfController;
        private LiveStreamServer _lfStreamServer;
        private int? _lfBoundPort;

        private void InitializeHeaderModeSelector()
        {
            btnModeSettings = new Button
            {
                Text = "Settings",
                Location = new Point(190, 6),
                Size = new Size(84, 28),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                TabStop = false,
            };
            btnModeSettings.FlatAppearance.BorderSize = 0;
            btnModeSettings.Click += (s, e) => SwitchAppMode("settings");

            btnModeLiveFeedback = new Button
            {
                Text = "Live Feedback",
                Location = new Point(276, 6),
                Size = new Size(112, 28),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                TabStop = false,
            };
            btnModeLiveFeedback.FlatAppearance.BorderSize = 0;
            btnModeLiveFeedback.Click += (s, e) => SwitchAppMode("live_feedback");

            pnlTitleBar.Controls.Add(btnModeSettings);
            pnlTitleBar.Controls.Add(btnModeLiveFeedback);
            UpdateHeaderModeSelectorStyle();
        }

        private void UpdateHeaderModeSelectorStyle()
        {
            if (btnModeSettings == null || btnModeLiveFeedback == null)
                return;

            bool isLive = activeAppMode == "live_feedback";
            btnModeSettings.BackColor = !isLive ? ColorAccent : ColorInputBg;
            btnModeSettings.ForeColor = !isLive ? Color.White : ColorTextMuted;

            btnModeLiveFeedback.BackColor = isLive ? ColorAccent : ColorInputBg;
            btnModeLiveFeedback.ForeColor = isLive ? Color.White : ColorTextMuted;
        }

        private void InitializeLiveFeedbackMode()
        {
            _lfConfig = LiveFeedbackConfig.Load();
            _lfAudio = new AudioCuePlayer(
                volume: _lfConfig.Volume / 100.0,
                maxLossS: _lfConfig.MaxLossS);
            _lfController = new LiveFeedbackController(audio: _lfAudio);

            BuildLiveFeedbackPanel();

            timerLiveFeedbackUi = new System.Windows.Forms.Timer
            {
                Interval = 100,
            };
            timerLiveFeedbackUi.Tick += (s, e) =>
            {
                if (!IsDisposed && activeAppMode == "live_feedback" && WindowState != FormWindowState.Minimized)
                    RenderLiveFeedbackSnapshot();
            };

            this.Resize += (s, e) => UpdateLiveFeedbackUiTimerState();
        }

        private void BuildLiveFeedbackPanel()
        {
            pnlLiveFeedback = new Panel
            {
                Location = new Point(0, 40),
                Size = new Size(this.Width, this.Height - 40),
                BackColor = ColorBg,
                Visible = false,
            };

            // 1. Top Control Bar (Enable, Port, OBS/Overlay/Reset)
            var topBar = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(pnlLiveFeedback.Width, 46),
                BackColor = ColorSidebar,
            };

            chkLfEnabled = new CheckBox
            {
                Text = "Enable Live Feedback",
                Location = new Point(14, 12),
                AutoSize = true,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = ColorText,
                Checked = _lfConfig.Enabled,
                Cursor = Cursors.Hand,
            };
            chkLfEnabled.CheckedChanged += ChkLfEnabled_CheckedChanged;
            topBar.Controls.Add(chkLfEnabled);

            var lblPort = new Label
            {
                Text = "Port:",
                Location = new Point(194, 14),
                AutoSize = true,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = ColorTextMuted,
            };
            topBar.Controls.Add(lblPort);

            txtLfPort = new TextBox
            {
                Location = new Point(230, 11),
                Size = new Size(58, 24),
                BackColor = ColorInputBg,
                ForeColor = ColorText,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9f),
                Text = _lfConfig.Port.ToString(CultureInfo.InvariantCulture),
            };
            topBar.Controls.Add(txtLfPort);

            btnLfApplyPort = new FlatButton("Apply", 56, 25)
            {
                Location = new Point(294, 11),
                BackColor = ColorInputBg,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            };
            btnLfApplyPort.Click += BtnLfApplyPort_Click;
            topBar.Controls.Add(btnLfApplyPort);

            btnLfCopyObs = new FlatButton("Copy OBS URL", 112, 26)
            {
                Location = new Point(468, 10),
                BackColor = ColorInputBg,
                ForeColor = ColorSuccess,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            };
            btnLfCopyObs.Click += BtnLfCopyObs_Click;
            topBar.Controls.Add(btnLfCopyObs);

            btnLfPreviewOverlay = new FlatButton("Preview Overlay", 120, 26)
            {
                Location = new Point(586, 10),
                BackColor = ColorInputBg,
                ForeColor = ColorInfo,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            };
            btnLfPreviewOverlay.Click += BtnLfPreviewOverlay_Click;
            topBar.Controls.Add(btnLfPreviewOverlay);

            btnLfResetBenchmarks = new FlatButton("Reset", 86, 26)
            {
                Location = new Point(712, 10),
                BackColor = ColorInputBg,
                ForeColor = ColorWarning,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            };
            btnLfResetBenchmarks.Click += (s, e) =>
            {
                _lfController.ResetBenchmarks();
                RenderLiveFeedbackSnapshot();
            };
            topBar.Controls.Add(btnLfResetBenchmarks);

            pnlLiveFeedback.Controls.Add(topBar);

            // 2. Audio Bar (Volume slider + Max Loss (s), no mute checkbox, no test buttons)
            var audioBar = new Panel
            {
                Location = new Point(0, 47),
                Size = new Size(pnlLiveFeedback.Width, 44),
                BackColor = ColorTitleBar,
            };

            var lblVol = new Label
            {
                Text = "Volume:",
                Location = new Point(14, 13),
                AutoSize = true,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = ColorText,
            };
            audioBar.Controls.Add(lblVol);

            trkLfVolume = new TrackBar
            {
                AutoSize = false,
                Location = new Point(72, 8),
                Size = new Size(160, 30),
                Minimum = 0,
                Maximum = 100,
                TickStyle = TickStyle.None,
                BackColor = ColorTitleBar,
                Value = _lfConfig.Volume,
            };
            trkLfVolume.ValueChanged += (s, e) => OnLfAudioChanged();
            audioBar.Controls.Add(trkLfVolume);

            lblLfVolumeValue = new Label
            {
                Text = $"{_lfConfig.Volume}%",
                Location = new Point(236, 13),
                Size = new Size(42, 18),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = ColorText,
            };
            audioBar.Controls.Add(lblLfVolumeValue);

            var lblMaxLoss = new Label
            {
                Text = "Max Loss (s):",
                Location = new Point(292, 13),
                AutoSize = true,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = ColorText,
            };
            audioBar.Controls.Add(lblMaxLoss);

            numLfMaxLoss = new NumericUpDown
            {
                Location = new Point(382, 10),
                Size = new Size(68, 24),
                DecimalPlaces = 2,
                Increment = 0.05m,
                Minimum = 0.10m,
                Maximum = 2.00m,
                BackColor = ColorInputBg,
                ForeColor = ColorText,
                Font = new Font("Segoe UI", 9f),
                Value = (decimal)Math.Max(0.10, Math.Min(2.00, _lfConfig.MaxLossS)),
            };
            numLfMaxLoss.ValueChanged += (s, e) => OnLfAudioChanged();
            audioBar.Controls.Add(numLfMaxLoss);

            pnlLiveFeedback.Controls.Add(audioBar);

            // 3. Status Strip
            var statusStrip = new Panel
            {
                Location = new Point(0, 92),
                Size = new Size(pnlLiveFeedback.Width, 44),
                BackColor = ColorBg,
            };

            lblLfListen = new Label
            {
                Location = new Point(14, 4),
                Size = new Size(370, 18),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = ColorTextMuted,
                Text = "○ Disabled",
                AutoEllipsis = true,
            };
            statusStrip.Controls.Add(lblLfListen);

            lblLfGaze = new Label
            {
                Location = new Point(392, 4),
                Size = new Size(414, 18),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = ColorTextMuted,
                Text = "○ Gaze Standby",
                AutoEllipsis = true,
            };
            statusStrip.Controls.Add(lblLfGaze);

            lblLfSession = new Label
            {
                Location = new Point(14, 23),
                Size = new Size(370, 18),
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = ColorTextMuted,
                Text = "No active session",
                AutoEllipsis = true,
            };
            statusStrip.Controls.Add(lblLfSession);

            lblLfTrack = new Label
            {
                Location = new Point(392, 23),
                Size = new Size(414, 18),
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = ColorTextMuted,
                Text = "Enable Live Feedback to listen on localhost.",
                AutoEllipsis = true,
            };
            statusStrip.Controls.Add(lblLfTrack);

            pnlLiveFeedback.Controls.Add(statusStrip);

            // 4. Hero Last Turn-Exit Card
            var hero = new Panel
            {
                Location = new Point(14, 140),
                Size = new Size(792, 62),
                BackColor = ColorTitleBar,
            };

            lblLfHeroTurn = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(520, 22),
                Font = new Font("Segoe UI", 11f, FontStyle.Bold),
                ForeColor = ColorTextMuted,
                Text = "Last Turn Exit: —",
                AutoEllipsis = true,
            };
            hero.Controls.Add(lblLfHeroTurn);

            lblLfHeroDetail = new Label
            {
                Location = new Point(14, 34),
                Size = new Size(520, 20),
                Font = new Font("Segoe UI", 9f),
                ForeColor = ColorTextMuted,
                Text = "",
                AutoEllipsis = true,
            };
            hero.Controls.Add(lblLfHeroDetail);

            lblLfHeroDelta = new Label
            {
                Location = new Point(542, 10),
                Size = new Size(236, 42),
                Font = new Font("Segoe UI", 16f, FontStyle.Bold),
                ForeColor = ColorText,
                TextAlign = ContentAlignment.MiddleRight,
                Text = _lfConfig.Enabled ? "Waiting for turn exit" : "Disabled",
            };
            hero.Controls.Add(lblLfHeroDelta);

            pnlLiveFeedback.Controls.Add(hero);

            // 5. Per-Turn Table
            lvLfTurns = new DoubleBufferedListView
            {
                Location = new Point(14, 210),
                Size = new Size(792, 256),
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                BackColor = ColorSidebar,
                ForeColor = ColorText,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9f),
            };
            lvLfTurns.Columns.Add("Turn", 172, HorizontalAlignment.Left);
            lvLfTurns.Columns.Add("Best (s)", 80, HorizontalAlignment.Right);
            lvLfTurns.Columns.Add("Corner Δt", 90, HorizontalAlignment.Right);
            lvLfTurns.Columns.Add("Exit km/h (Δ)", 134, HorizontalAlignment.Right);
            lvLfTurns.Columns.Add("Pred. Str Δt", 100, HorizontalAlignment.Right);
            lvLfTurns.Columns.Add("Pred. Total Δt", 106, HorizontalAlignment.Right);
            lvLfTurns.Columns.Add("Actual Total Δt", 106, HorizontalAlignment.Right);
            pnlLiveFeedback.Controls.Add(lvLfTurns);

            this.Controls.Add(pnlLiveFeedback);
            _lfUiReady = true;
        }

        private void ScaleLiveFeedbackColumns(Func<int, int> scalePx)
        {
            if (lvLfTurns == null || lvLfTurns.Columns.Count < 7)
                return;

            int[] baseWidths = { 172, 80, 90, 134, 100, 106, 106 };
            for (int i = 0; i < baseWidths.Length; i++)
                lvLfTurns.Columns[i].Width = scalePx(baseWidths[i]);
        }

        private void SwitchAppMode(string mode)
        {
            if (activeAppMode == mode)
                return;

            activeAppMode = mode;
            UpdateHeaderModeSelectorStyle();

            bool isLive = mode == "live_feedback";
            pnlSidebar.Visible = !isLive;
            pnlContent.Visible = !isLive;
            pnlLiveFeedback.Visible = isLive;

            if (isLive)
            {
                pnlLiveFeedback.BringToFront();
                RenderLiveFeedbackSnapshot();
            }

            UpdateLiveFeedbackUiTimerState();
        }

        private void UpdateLiveFeedbackUiTimerState()
        {
            if (timerLiveFeedbackUi == null)
                return;
            bool shouldRun = activeAppMode == "live_feedback" && WindowState != FormWindowState.Minimized;
            if (shouldRun && !timerLiveFeedbackUi.Enabled)
                timerLiveFeedbackUi.Start();
            else if (!shouldRun && timerLiveFeedbackUi.Enabled)
                timerLiveFeedbackUi.Stop();
        }

        private List<PluginConfig> GatherInstalledConfigs()
        {
            var list = new List<PluginConfig>();
            if (!string.IsNullOrEmpty(rf2Path) && InstallManager.IsValidRF2Directory(rf2Path))
            {
                string rf2Cfg = Path.Combine(rf2Path, @"Bin64\Plugins\BrBrDbTelemetry.json");
                if (File.Exists(rf2Cfg))
                {
                    try { list.Add(ConfigHelper.Deserialize(File.ReadAllText(rf2Cfg))); } catch { }
                }
            }
            if (!string.IsNullOrEmpty(CurrentDaemonInstallPath))
            {
                string daemonCfg = Path.Combine(CurrentDaemonInstallPath, "BrBrDbTelemetry.json");
                if (File.Exists(daemonCfg))
                {
                    try { list.Add(ConfigHelper.Deserialize(File.ReadAllText(daemonCfg))); } catch { }
                }
            }
            if (list.Count == 0 && config != null)
                list.Add(config);
            return list;
        }

        private void RefreshLiveFeedbackServerFromConfigs()
        {
            if (_lfController == null)
                return;
            var configs = GatherInstalledConfigs();
            InstallManager.ResolvePrimaryHttpSink(configs, out string serverUrl, out string apiKey);
            _lfController.SetServerConfig(serverUrl, apiKey);
        }

        private void StartLiveFeedbackIfEnabled()
        {
            RefreshLiveFeedbackServerFromConfigs();
            if (_lfConfig != null && _lfConfig.Enabled)
            {
                if (!StartLiveStreamServer(_lfConfig.Port, showErrorDialog: false))
                {
                    _suppressLfControlEvents = true;
                    try
                    {
                        _lfConfig.Enabled = false;
                        _lfConfig.Save();
                        chkLfEnabled.Checked = false;
                    }
                    finally
                    {
                        _suppressLfControlEvents = false;
                    }
                }
            }
            RenderLiveFeedbackSnapshot();
        }

        private void ShutdownLiveFeedback()
        {
            timerLiveFeedbackUi?.Stop();
            timerLiveFeedbackUi?.Dispose();
            timerLiveFeedbackUi = null;
            StopLiveStreamServer();
            _lfAudio?.Stop();
            _lfAudio?.Dispose();
        }

        private void OnRemoteLiveFeedbackShutdown()
        {
            StopLiveStreamServer();
            if (!IsDisposed && IsHandleCreated)
            {
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (!IsDisposed)
                        {
                            _suppressLfControlEvents = true;
                            try
                            {
                                _lfConfig.Enabled = false;
                                _lfConfig.Save();
                                chkLfEnabled.Checked = false;
                            }
                            finally
                            {
                                _suppressLfControlEvents = false;
                            }
                            RenderLiveFeedbackSnapshot();
                        }
                    }));
                }
                catch { }
            }
        }

        private bool StartLiveStreamServer(int port, bool showErrorDialog)
        {
            StopLiveStreamServer();

            LiveStreamServer MakeServer() => new LiveStreamServer(
                port: port,
                onHeader: _lfController.OnHeader,
                onSamples: _lfController.OnSamples,
                onGazeSamples: _lfController.OnGazeSamples,
                overlayHub: _lfController.OverlayHub,
                statusProvider: _lfController.HealthStatus,
                onShutdownRequest: OnRemoteLiveFeedbackShutdown);

            try
            {
                var srv = MakeServer();
                try
                {
                    srv.Start();
                }
                catch (Exception)
                {
                    if (port > 0 && LiveStreamServer.ProbeHealth(port) && LiveStreamServer.RequestLocalShutdown(port))
                    {
                        var deadline = DateTime.UtcNow.AddMilliseconds(1500);
                        while (true)
                        {
                            Thread.Sleep(150);
                            srv = MakeServer();
                            try
                            {
                                srv.Start();
                                break;
                            }
                            catch
                            {
                                if (DateTime.UtcNow >= deadline)
                                    throw;
                            }
                        }
                    }
                    else
                    {
                        throw;
                    }
                }

                _lfStreamServer = srv;
                _lfBoundPort = srv.BoundPort;
                return true;
            }
            catch (Exception ex)
            {
                _lfBoundPort = null;
                if (showErrorDialog)
                {
                    MessageBox.Show(
                        $"Failed to listen on 127.0.0.1:{port}: {ex.Message}",
                        "Live Feedback Port Error",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                return false;
            }
        }

        private void StopLiveStreamServer()
        {
            var srv = _lfStreamServer;
            _lfStreamServer = null;
            _lfBoundPort = null;
            if (srv != null)
            {
                try { srv.Stop(); } catch { }
            }
        }

        private void SyncLiveFeedbackSinksToInstalledConfigs(bool enabled, int port, int? previousPort = null)
        {
            bool daemonChanged = false;
            bool anyChanged = false;

            if (!string.IsNullOrEmpty(rf2Path) && InstallManager.IsValidRF2Directory(rf2Path))
            {
                string rf2Cfg = Path.Combine(rf2Path, @"Bin64\Plugins\BrBrDbTelemetry.json");
                try
                {
                    if (InstallManager.SyncLiveFeedbackSinkOnDisk(rf2Cfg, enabled, port, previousPort))
                        anyChanged = true;
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(CurrentDaemonInstallPath))
            {
                string daemonCfg = Path.Combine(CurrentDaemonInstallPath, "BrBrDbTelemetry.json");
                try
                {
                    if (InstallManager.SyncLiveFeedbackSinkOnDisk(daemonCfg, enabled, port, previousPort))
                    {
                        daemonChanged = true;
                        anyChanged = true;
                    }
                }
                catch { }
            }

            if (anyChanged && isInstalled)
            {
                LoadConfigFromFile();
            }

            if (daemonChanged && InstallManager.IsDaemonRunning())
            {
                try
                {
                    InstallManager.RestartDaemon(CurrentDaemonInstallPath);
                    UpdateDaemonStatusUI();
                }
                catch { }
            }
        }

        private void SyncLiveFeedbackSinksIfEnabled()
        {
            if (_lfConfig != null && _lfConfig.Enabled)
                SyncLiveFeedbackSinksToInstalledConfigs(true, _lfConfig.Port);
        }

        private void ChkLfEnabled_CheckedChanged(object sender, EventArgs e)
        {
            if (!_lfUiReady || _suppressLfControlEvents)
                return;

            bool wantEnabled = chkLfEnabled.Checked;
            if (wantEnabled)
            {
                if (!int.TryParse(txtLfPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) ||
                    parsedPort < 1 || parsedPort > 65535)
                {
                    MessageBox.Show("Please enter a valid port between 1 and 65535.", "Invalid Port", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _suppressLfControlEvents = true;
                    chkLfEnabled.Checked = false;
                    _suppressLfControlEvents = false;
                    return;
                }

                int prevPort = _lfConfig.Port;
                _lfConfig.Port = parsedPort;
                RefreshLiveFeedbackServerFromConfigs();

                if (!StartLiveStreamServer(parsedPort, showErrorDialog: true))
                {
                    _suppressLfControlEvents = true;
                    chkLfEnabled.Checked = false;
                    _suppressLfControlEvents = false;
                    _lfConfig.Enabled = false;
                    _lfConfig.Save();
                    RenderLiveFeedbackSnapshot();
                    return;
                }

                _lfConfig.Enabled = true;
                _lfConfig.Save();
                SyncLiveFeedbackSinksToInstalledConfigs(true, parsedPort, prevPort);
            }
            else
            {
                StopLiveStreamServer();
                _lfConfig.Enabled = false;
                _lfConfig.Save();
                SyncLiveFeedbackSinksToInstalledConfigs(false, _lfConfig.Port);
            }

            RenderLiveFeedbackSnapshot();
        }

        private void BtnLfApplyPort_Click(object sender, EventArgs e)
        {
            if (!int.TryParse(txtLfPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int newPort) ||
                newPort < 1 || newPort > 65535)
            {
                MessageBox.Show("Please enter a port between 1 and 65535.", "Invalid Port", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int prevPort = _lfConfig.Port;
            _lfConfig.Port = newPort;
            _lfConfig.Save();

            if (_lfConfig.Enabled)
            {
                if (!StartLiveStreamServer(newPort, showErrorDialog: true))
                {
                    _lfConfig.Port = prevPort;
                    _lfConfig.Save();
                    txtLfPort.Text = prevPort.ToString(CultureInfo.InvariantCulture);
                    StartLiveStreamServer(prevPort, showErrorDialog: false);
                    RenderLiveFeedbackSnapshot();
                    return;
                }
                SyncLiveFeedbackSinksToInstalledConfigs(true, newPort, prevPort);
            }

            RenderLiveFeedbackSnapshot();
        }

        private void OnLfAudioChanged()
        {
            if (!_lfUiReady || _suppressLfControlEvents)
                return;

            int vol = trkLfVolume.Value;
            double maxLoss = (double)numLfMaxLoss.Value;
            lblLfVolumeValue.Text = $"{vol}%";

            _lfAudio.SetVolume(vol / 100.0);
            _lfAudio.SetMaxLossS(maxLoss);

            _lfConfig.Volume = vol;
            _lfConfig.MaxLossS = maxLoss;
            _lfConfig.Save();
        }

        private string GetOverlayUrl()
        {
            int port = _lfBoundPort ?? (_lfConfig != null ? _lfConfig.Port : LiveFeedbackConfig.DefaultPort);
            return $"http://127.0.0.1:{port}/overlay";
        }

        private void BtnLfCopyObs_Click(object sender, EventArgs e)
        {
            try
            {
                Clipboard.SetText(GetOverlayUrl());
                btnLfCopyObs.Text = "Copied!";
                var t = new System.Windows.Forms.Timer { Interval = 1500 };
                t.Tick += (s, ev) =>
                {
                    t.Stop();
                    t.Dispose();
                    if (!IsDisposed)
                        btnLfCopyObs.Text = "Copy OBS URL";
                };
                t.Start();
            }
            catch { }
        }

        private void BtnLfPreviewOverlay_Click(object sender, EventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(GetOverlayUrl()) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to open overlay URL: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void RenderLiveFeedbackSnapshot()
        {
            if (!_lfUiReady || _lfController == null)
                return;

            var snap = _lfController.Snapshot();
            double nowMono = LiveFeedbackController.NowMonotonic();

            if (!_lfConfig.Enabled || _lfStreamServer == null || !_lfBoundPort.HasValue)
            {
                lblLfListen.Text = "○ Disabled (enable to listen on 127.0.0.1)";
                lblLfListen.ForeColor = ColorTextMuted;
            }
            else
            {
                bool recentlyActive = snap.LastPacketMono > 0.0 && (nowMono - snap.LastPacketMono) < 3.0;
                if (_lfStreamServer.ActiveConnections > 0 || recentlyActive)
                {
                    lblLfListen.Text = $"● Connected (127.0.0.1:{_lfBoundPort.Value})";
                    lblLfListen.ForeColor = ColorSuccess;
                }
                else
                {
                    lblLfListen.Text = $"● Listening 127.0.0.1:{_lfBoundPort.Value} (waiting for simulator)";
                    lblLfListen.ForeColor = ColorInfo;
                }
            }

            if (snap.LastGazeMono > 0.0 && (nowMono - snap.LastGazeMono) < 3.0)
            {
                if (snap.LastGazeValid)
                {
                    lblLfGaze.Text = $"● Gaze Tracking ({snap.GazeValidReceived})";
                    lblLfGaze.ForeColor = ColorSuccess;
                }
                else
                {
                    lblLfGaze.Text = $"● Gaze Connected — No Eyes ({snap.GazeSamplesReceived})";
                    lblLfGaze.ForeColor = ColorWarning;
                }
            }
            else
            {
                lblLfGaze.Text = snap.GazeSamplesReceived > 0
                    ? $"○ Gaze Standby (rx: {snap.GazeSamplesReceived})"
                    : "○ Gaze Standby";
                lblLfGaze.ForeColor = ColorTextMuted;
            }

            if (snap.SessionActive)
            {
                string clsPart = !string.IsNullOrEmpty(snap.ClassName) ? $" / {snap.ClassName}" : "";
                lblLfSession.Text = $"{snap.DriverName} — {snap.TrackName} ({snap.League}{clsPart}) | Lap {snap.LapNum} | Samples: {snap.SamplesReceived}";
                lblLfSession.ForeColor = ColorText;
            }
            else
            {
                lblLfSession.Text = "No active session (waiting for simulator stream)";
                lblLfSession.ForeColor = ColorTextMuted;
            }

            lblLfTrack.Text = _lfConfig.Enabled
                ? snap.TrackStatus
                : "Enable Live Feedback to listen for telemetry.";
            lblLfTrack.ForeColor = snap.TrackError ? ColorDanger : ColorTextMuted;

            var ev = snap.LastExitEvent;
            if (snap.TrackError)
            {
                lblLfHeroTurn.Text = "Track Load Failed";
                lblLfHeroTurn.ForeColor = ColorDanger;
                lblLfHeroDetail.Text = snap.TrackStatus;
                lblLfHeroDetail.ForeColor = ColorDanger;
                lblLfHeroDelta.Text = "ERROR";
                lblLfHeroDelta.ForeColor = ColorDanger;
            }
            else if (ev == null)
            {
                lblLfHeroTurn.Text = "Last Turn Exit: —";
                lblLfHeroTurn.ForeColor = ColorTextMuted;
                lblLfHeroDetail.Text = "";
                lblLfHeroDetail.ForeColor = ColorTextMuted;
                lblLfHeroDelta.Text = _lfConfig.Enabled ? "Waiting for turn exit" : "Disabled";
                lblLfHeroDelta.ForeColor = ColorText;
            }
            else
            {
                lblLfHeroTurn.Text = $"Lap {ev.LapNum} — {ev.TurnName}";
                lblLfHeroTurn.ForeColor = ColorInfo;
                double exitKmh = ev.ExitSpeedMs * 3.6;
                if (!ev.HasBenchmark)
                {
                    lblLfHeroDetail.Text = $"Corner: {ev.CornerTimeS:F3}s | Exit: {exitKmh:F1} km/h";
                    lblLfHeroDetail.ForeColor = ColorTextMuted;
                    lblLfHeroDelta.Text = "Baseline Pass";
                    lblLfHeroDelta.ForeColor = ColorTextMuted;
                }
                else
                {
                    double refKmh = (ev.RefExitSpeedMs ?? 0.0) * 3.6;
                    double dv = exitKmh - refKmh;
                    lblLfHeroDetail.Text =
                        $"Corner: {FormatSignedDelta(ev.CornerDeltaS)} | " +
                        $"Exit: {exitKmh:F1} km/h ({dv:+0.0;-0.0;+0.0}) | " +
                        $"Pred. Str: {FormatSignedDelta(ev.PredStraightDeltaS)}";
                    lblLfHeroDetail.ForeColor = ColorTextMuted;

                    double tot = ev.PredTotalDeltaS ?? 0.0;
                    Color deltaColor;
                    string prefix = "";
                    if (ev.IsNewBestPredicted)
                    {
                        deltaColor = ColorSuccess;
                        prefix = "NEW BEST ";
                    }
                    else if (tot <= 0.10)
                    {
                        deltaColor = ColorInfo;
                    }
                    else if (tot <= 0.25)
                    {
                        deltaColor = ColorWarning;
                    }
                    else
                    {
                        deltaColor = ColorDanger;
                    }
                    lblLfHeroDelta.Text = $"{prefix}{tot:+0.000;-0.000;+0.000}s";
                    lblLfHeroDelta.ForeColor = deltaColor;
                }
            }

            UpdateTurnTable(snap.TurnRows);
        }

        private void UpdateTurnTable(List<TurnUiRow> rows)
        {
            if (lvLfTurns == null)
                return;

            bool rebuild = lvLfTurns.Items.Count != rows.Count;
            if (!rebuild)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if ((int)lvLfTurns.Items[i].Tag != rows[i].TurnIndex)
                    {
                        rebuild = true;
                        break;
                    }
                }
            }

            if (rebuild)
            {
                lvLfTurns.BeginUpdate();
                try
                {
                    lvLfTurns.Items.Clear();
                    foreach (var r in rows)
                    {
                        var item = new ListViewItem(r.TurnName) { Tag = r.TurnIndex };
                        for (int c = 0; c < 6; c++)
                            item.SubItems.Add("—");
                        lvLfTurns.Items.Add(item);
                    }
                }
                finally
                {
                    lvLfTurns.EndUpdate();
                }
            }

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var item = lvLfTurns.Items[i];
                string[] cols =
                {
                    r.TurnName ?? "",
                    r.BestTotalTimeS.HasValue ? r.BestTotalTimeS.Value.ToString("F3", CultureInfo.InvariantCulture) : "—",
                    FormatSignedDelta(r.LastCornerDeltaS),
                    FormatExitKmh(r.LastExitSpeedKmh, r.RefExitSpeedKmh),
                    FormatSignedDelta(r.PredStraightDeltaS),
                    FormatSignedDelta(r.PredTotalDeltaS),
                    FormatSignedDelta(r.ActualTotalDeltaS),
                };
                for (int c = 0; c < cols.Length; c++)
                {
                    if (!string.Equals(item.SubItems[c].Text, cols[c], StringComparison.Ordinal))
                        item.SubItems[c].Text = cols[c];
                }
            }
        }

        private static string FormatSignedDelta(double? val)
        {
            if (!val.HasValue)
                return "—";
            return val.Value.ToString("+0.000;-0.000;+0.000", CultureInfo.InvariantCulture) + "s";
        }

        private static string FormatExitKmh(double? curr, double? reference)
        {
            if (!curr.HasValue)
                return "—";
            if (!reference.HasValue)
                return curr.Value.ToString("F1", CultureInfo.InvariantCulture);
            double diff = curr.Value - reference.Value;
            return $"{curr.Value.ToString("F1", CultureInfo.InvariantCulture)} ({diff.ToString("+0.0;-0.0;+0.0", CultureInfo.InvariantCulture)})";
        }

        private sealed class DoubleBufferedListView : ListView
        {
            public DoubleBufferedListView()
            {
                DoubleBuffered = true;
            }
        }
    }
}
