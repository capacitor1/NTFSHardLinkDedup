using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NTFSHardLinkDedup.Src;

namespace NTFSHardLinkDedup
{
    public partial class Form1 : Form
    {
        private const int SortOnBackgroundThreshold = 50_000;
        private const int MaxLogChars = 1_000_000;
        private const int AutoSaveMinEntries = 50_000;
        private const int AutoSaveForceEntries = 200_000;

        private Panel? _loadingPanel;
        private Label? _loadingLabel;
        private ProgressBar? _loadingProgressBar;
        private Button? _loadingCancelButton;
        private TabPage? _currentLoadingTabPage;
        private CancellationTokenSource? _activeLoadingCts;

        private List<HashRow> _rows = [];
        private int _sortColumn = -1;
        private bool _sortAscending = true;

        private SearchMode _searchMode = SearchMode.CaseSensitive;
        private List<HashListSearcher> _searchers = [];
        private List<string> _hlfPaths = [];

        private ulong _tmpTotalSize;
        private int _tmpResultCount;

        private volatile bool _stopRequested;
        private bool _isRunning;
        private bool _closeAfterCurrent;

        private int _isSearching;
        private int _isLoading;
        private int _isSorting;
        private CancellationTokenSource? _searchCts;
        private CancellationTokenSource? _loadCts;
        private CancellationTokenSource? _sortCts;
        private CancellationTokenSource? _runCts;

        private readonly Lock _logLock = new();
        private readonly StringBuilder _pendingLog = new();
        private System.Windows.Forms.Timer? _logFlushTimer;

        public Form1()
        {
            InitializeComponent();
            InitListView();
            InitLogFlushTimer();

            FileAssociationHelper.RegisterOnStartupIfUnregistered();

            using Icon? appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (appIcon != null)
                Icon = (Icon)appIcon.Clone();

            Load += Form1_Load;
            FormClosed += Form1_FormClosed;

            UpdateModeButton();

            string[] args = Environment.GetCommandLineArgs()[1..];
            var hlfPaths = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];

                if (arg.Equals("--root", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length)
                        M_P_RootPath.Text = args[++i];
                }
                else if (arg.StartsWith("--root=", StringComparison.OrdinalIgnoreCase))
                {
                    M_P_RootPath.Text = arg["--root=".Length..];
                }
                else if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    hlfPaths.Add(arg);
                }
            }

            if (hlfPaths.Count > 0)
            {
                _hlfPaths = hlfPaths;
                TabCtrl.SelectedIndex = 1;
            }
        }

        private async void Form1_Load(object? sender, EventArgs e)
        {
            try
            {
                if (_hlfPaths.Count == 0)
                {
                    V_Count.Text = "Loaded 0 hashes and 0 items";
                    return;
                }

                await LoadAllHLF();
            }
            catch (Exception ex)
            {
                Log("Failed to load HashList: " + ex);
            }
        }

        private void InitLogFlushTimer()
        {
            _logFlushTimer = new System.Windows.Forms.Timer { Interval = 200 };
            _logFlushTimer.Tick += (_, _) => FlushLog();
            _logFlushTimer.Start();
        }

        #region Loading overlay

        private void ShowTabLoading(TabPage tabPage, CancellationTokenSource? cts, string text)
        {
            _currentLoadingTabPage = tabPage;

            if (_loadingPanel is null || _loadingPanel.IsDisposed)
                CreateLoadingPanel();

            if (_loadingPanel!.Parent != tabPage)
                tabPage.Controls.Add(_loadingPanel);

            _activeLoadingCts = cts;
            _loadingLabel!.Text = text;
            _loadingCancelButton!.Visible = cts is not null;
            _loadingCancelButton.Enabled = cts is not null;

            CenterLoadingPanel(tabPage);

            _loadingPanel.Visible = true;
            _loadingPanel.Enabled = true;
            _loadingPanel.BringToFront();

            _loadingProgressBar!.Style = ProgressBarStyle.Marquee;
            _loadingProgressBar.MarqueeAnimationSpeed = 30;

            tabPage.SizeChanged -= TabPage_SizeChanged;
            tabPage.SizeChanged += TabPage_SizeChanged;
        }

        private void UpdateLoadingText(string text)
        {
            if (_loadingLabel is not null && !_loadingLabel.IsDisposed)
                _loadingLabel.Text = text;
        }

        private void HideTabLoading()
        {
            if (_currentLoadingTabPage is null)
                return;

            TabPage tabPage = _currentLoadingTabPage;

            if (_loadingPanel is not null && !_loadingPanel.IsDisposed)
            {
                _loadingProgressBar!.MarqueeAnimationSpeed = 0;
                _loadingPanel.Visible = false;
            }

            tabPage.SizeChanged -= TabPage_SizeChanged;
            _currentLoadingTabPage = null;
            _activeLoadingCts = null;
        }

        private void CreateLoadingPanel()
        {
            _loadingPanel = new Panel
            {
                Width = 240,
                Height = 112,
                Visible = false,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            _loadingLabel = new Label
            {
                Text = "Loading...",
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Width = 220,
                Height = 30,
                Left = 10,
                Top = 10,
                Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Regular)
            };

            _loadingProgressBar = new ProgressBar
            {
                Width = 200,
                Height = 22,
                Left = 20,
                Top = 48,
                Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 30
            };

            _loadingCancelButton = new Button
            {
                Text = "Cancel",
                Width = 90,
                Height = 23,
                Left = 75,
                Top = 78,
                Visible = false
            };
            _loadingCancelButton.Click += (_, _) =>
            {
                _activeLoadingCts?.Cancel();
                _loadingLabel!.Text = "Cancelling...";
                _loadingCancelButton!.Enabled = false;
            };

            _loadingPanel.Controls.Add(_loadingLabel);
            _loadingPanel.Controls.Add(_loadingProgressBar);
            _loadingPanel.Controls.Add(_loadingCancelButton);
        }

        private void CenterLoadingPanel(TabPage tabPage)
        {
            if (_loadingPanel is null || _loadingPanel.IsDisposed)
                return;

            int x = (tabPage.ClientSize.Width - _loadingPanel.Width) / 2;
            int y = (tabPage.ClientSize.Height - _loadingPanel.Height) / 2;

            _loadingPanel.Location = new Point(Math.Max(x, 0), Math.Max(y, 0));
        }

        private void TabPage_SizeChanged(object? sender, EventArgs e)
        {
            if (sender is TabPage tabPage)
                CenterLoadingPanel(tabPage);
        }

        #endregion

        #region Result list

        private void InitListView()
        {
            V_S_Result.View = View.Details;
            V_S_Result.FullRowSelect = true;
            V_S_Result.GridLines = true;
            V_S_Result.HideSelection = false;
            V_S_Result.VirtualMode = true;
            V_S_Result.VirtualListSize = 0;
            V_S_Result.RetrieveVirtualItem += V_S_Result_RetrieveVirtualItem;
            V_S_Result.ColumnClick += V_S_Result_ColumnClick;
        }

        private void V_S_Result_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
        {
            if (e.ItemIndex < 0 || e.ItemIndex >= _rows.Count)
            {
                e.Item = new ListViewItem();
                return;
            }

            HashRow row = _rows[e.ItemIndex];
            var item = new ListViewItem(row.Hash.ToString());
            item.SubItems.Add(row.DisplayPath);
            item.SubItems.Add(row.GetSizeDisplay(UI_ViewKBOnly.Checked, UI_IsIEC.Checked));
            e.Item = item;
        }

        private async void V_S_Result_ColumnClick(object? sender, ColumnClickEventArgs e)
        {
            int column = e.Column;
            bool ascending = _sortColumn == column ? !_sortAscending : true;
            await SortRowsAsync(column, ascending);
        }

        private async Task SortRowsAsync(int column, bool ascending)
        {
            if (_rows.Count == 0)
            {
                _sortColumn = column;
                _sortAscending = ascending;
                UpdateColumnHeaderText();
                return;
            }

            if (_rows.Count < SortOnBackgroundThreshold)
            {
                Comparison<HashRow> smallComparison = CreateComparison(column, ascending);
                _rows.Sort(smallComparison);
                _sortColumn = column;
                _sortAscending = ascending;
                UpdateColumnHeaderText();
                V_S_Result.Invalidate();
                return;
            }

            if (Interlocked.Exchange(ref _isSorting, 1) != 0)
                return;

            if (Volatile.Read(ref _isSearching) != 0 || Volatile.Read(ref _isLoading) != 0)
            {
                Volatile.Write(ref _isSorting, 0);
                return;
            }

            var cts = new CancellationTokenSource();
            _sortCts = cts;

            try
            {
                HashRow[] snapshot = _rows.ToArray();
                Comparison<HashRow> comparison = CreateComparison(column, ascending, cts.Token);

                V_S.Enabled = false;
                V_S_Result.Enabled = false;
                ShowTabLoading(Page_View, cts, "Sorting...");

                await Task.Run(() =>
                {
                    Array.Sort(snapshot, comparison);
                    cts.Token.ThrowIfCancellationRequested();
                }, cts.Token);

                _rows = [.. snapshot];
                _sortColumn = column;
                _sortAscending = ascending;
                V_S_Result.VirtualListSize = _rows.Count;
                UpdateColumnHeaderText();
                V_S_Result.Invalidate();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Sort failed: " + ex.Message);
            }
            finally
            {
                HideTabLoading();
                V_S.Enabled = true;
                V_S_Result.Enabled = true;
                _sortCts = null;
                cts.Dispose();
                Volatile.Write(ref _isSorting, 0);
                TryFinishClose();
            }
        }

        private static Comparison<HashRow> CreateComparison(
            int column,
            bool ascending,
            CancellationToken cancellationToken = default)
        {
            Comparison<HashRow> comparison = column switch
            {
                0 => static (a, b) => a.Hash.CompareTo(b.Hash),
                1 => static (a, b) => string.Compare(a.DisplayPath, b.DisplayPath, StringComparison.OrdinalIgnoreCase),
                2 => static (a, b) => a.SizeBytes.CompareTo(b.SizeBytes),
                _ => static (_, _) => 0
            };

            int checks = 0;

            return (a, b) =>
            {
                if ((++checks & 0x03FF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                int result = comparison(a, b);
                return ascending ? result : -result;
            };
        }

        private void UpdateColumnHeaderText()
        {
            V_S_Result.Columns[0].Text = "SHA-256";
            V_S_Result.Columns[1].Text = "Path";
            V_S_Result.Columns[2].Text = "Size";

            if (_sortColumn >= 0 && _sortColumn < V_S_Result.Columns.Count)
                V_S_Result.Columns[_sortColumn].Text += _sortAscending ? " ▲" : " ▼";
        }

        private readonly struct HashRow(Hash256 hash, string displayPath, ulong sizeBytes)
        {
            public Hash256 Hash { get; } = hash;
            public string DisplayPath { get; } = displayPath;
            public ulong SizeBytes { get; } = sizeBytes;

            public string GetSizeDisplay(bool isKB, bool isIEC)
                => isKB ? Util.FormatBytesKB(SizeBytes) : Util.FormatBytes(SizeBytes, isIEC);
        }

        #endregion

        #region Run pipeline

        private async void M_T_Run_Click(object sender, EventArgs e)
        {
            string rootText = M_P_RootPath.Text.Trim();
            bool isMft = rootText.EndsWith(":\\$MFT", StringComparison.OrdinalIgnoreCase);

            if (rootText.Length == 0 || (!isMft && !Directory.Exists(rootText)))
            {
                MessageBox.Show("Invalid root path, please check again.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string saveText = M_P_SavePath.Text.Trim();
            if (saveText.Length == 0)
            {
                MessageBox.Show("Please select a HashList save path.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string savePath;
            try
            {
                savePath = Path.GetFullPath(saveText);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Invalid save path: " + ex.Message, "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (Directory.Exists(savePath))
            {
                MessageBox.Show("The save path points to a directory.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string? saveDirectory = Path.GetDirectoryName(savePath);
            if (string.IsNullOrEmpty(saveDirectory) || !Directory.Exists(saveDirectory))
            {
                MessageBox.Show("The save directory does not exist.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!CheckNTFS.TryGetDriveLetter(rootText, out char driveLetter))
            {
                MessageBox.Show($"Cannot get drive letter from '{rootText}'.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            (bool IsNTFS, string Message) ntfs = CheckNTFS.IsNtfs(driveLetter);
            if (!ntfs.IsNTFS)
            {
                MessageBox.Show(ntfs.Message, "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (isMft && !Util.IsRunAsAdministrator())
            {
                DialogResult dr = MessageBox.Show(
                    "MFT scan requires running as administrator.\r\nYes = Restart as admin",
                    "Info",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (dr == DialogResult.Yes)
                {
                    if (Util.RestartAsAdministrator(rootText))
                        Environment.Exit(0);

                    MessageBox.Show("Failed to restart as administrator.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }

                return;
            }

            string scanRoot = isMft
                ? $"{char.ToUpperInvariant(driveLetter)}:\\"
                : Path.GetFullPath(rootText);
            string exePath = Application.ExecutablePath;

            if (IsPathInside(savePath, scanRoot) || IsPathInside(exePath, scanRoot))
            {
                DialogResult dr = MessageBox.Show(
                    "Warning: the application executable or HashList save path overlaps the scanned root.\r\n" +
                    "This is not recommended and may produce undefined results. Continue anyway?",
                    "Warning",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (dr != DialogResult.Yes)
                    return;
            }

            M_P.Enabled = M_T_Run.Enabled = false;
            _isRunning = true;
            _stopRequested = false;
            CancellationTokenSource? runCts = null;
            DateTime startedAt = DateTime.Now;

            DiskScan? diskScan = null;
            MFTScan? mftScan = null;
            IoCounter? ioCounter = null;
            bool completed = false;
            bool canceled = false;

            try
            {
                runCts = new CancellationTokenSource();
                _runCts = runCts;

                string saveTempPath = savePath + ".tmp";
                string saveNewPath = savePath + ".new";
                TryDeleteFile(saveTempPath);
                TryDeleteFile(saveNewPath);

                bool append = false;
                if (File.Exists(savePath))
                {
                    DialogResult dr = MessageBox.Show(
                        "Save file already exists.\r\nYes = Append, No = Overwrite",
                        "Info",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);

                    if (dr == DialogResult.Yes)
                    {
                        append = true;
                    }
                    else
                    {
                        // 覆盖模式不提前删除旧文件；最终使用原子替换，任务失败时旧列表仍保留。
                        append = false;
                    }
                }

                HashStorageBuilder storageBuilder;
                if (append)
                {
                    storageBuilder = await HashStorageBuilder.RestoreFromFile(savePath, cancellationToken: runCts.Token);
                    if (storageBuilder.EntryCount == 0)
                        Log("Existing HashList is empty; continuing with an empty builder.");
                }
                else
                {
                    storageBuilder = new HashStorageBuilder();
                }

                M_S_Stage.Text = "Scanning disk...";
                IScanResult scanResult;
                string hashRoot;

                if (isMft)
                {
                    Log("Using scan mode = MFT");
                    hashRoot = $"{char.ToUpperInvariant(driveLetter)}:\\";
                    mftScan = new MFTScan(driveLetter);

                    Action<ScanStats> handler = OnMftStats;
                    mftScan.StatsUpdated += handler;

                    try
                    {
                        ScanResult result = await mftScan.Scan(() => _stopRequested, runCts.Token);
                        scanResult = result;

                        M_S_Counter.Text = FormatMftCounter(result.Stats);
                        M_S_Stage.Text = FormatMftStage(result.Stats);
                        Log("Scan finished:\r\n" + FormatMftStage(result.Stats));
                    }
                    finally
                    {
                        mftScan.StatsUpdated -= handler;
                    }
                }
                else
                {
                    Log("Using scan mode = Normal");
                    hashRoot = Path.GetFullPath(rootText);
                    diskScan = new DiskScan(hashRoot);
                    diskScan.Scan();

                    Task scanUiTask = UpdateDiskScanUiAsync(diskScan);
                    try
                    {
                        await diskScan.Completion;
                    }
                    finally
                    {
                        try { await scanUiTask; } catch { }
                    }

                    scanResult = diskScan.GetList();
                }

                if (!append)
                {
                    long estimatedCapacity = Math.Min(scanResult.Count / 2, int.MaxValue);
                    storageBuilder = new HashStorageBuilder((int)estimatedCapacity);
                }

                var skippedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var progress = new HashProgress(scanResult.Count);

                ioCounter = new IoCounter();
                ioCounter.Start();

                M_S_Stage.Text = "Calculating SHA-256...";
                Task hashUiTask = UpdateHashProgressUiAsync(progress, ioCounter);

                try
                {
                    await Task.Run(() => ProcessScanEntries(
                        scanResult,
                        hashRoot,
                        storageBuilder,
                        skippedPaths,
                        progress,
                        saveTempPath,
                        runCts.Token));
                }
                finally
                {
                    Volatile.Write(ref progress.Finished, 1);
                    try { await hashUiTask; } catch { }
                }

                Log($"SHA-256 finished:\r\n{progress.Processed} / {progress.Total} , {progress.Errors} errors\r\nSkip exists : {progress.Exists}\r\nProcessRead: {Util.ToMBpsString(ioCounter.ReadSpeed)}");

                M_S_Stage.Text = "Creating hardlink...";
                var linkBuilder = new NtfsHardLinkBuilder(
                    hashRoot,
                    storageBuilder,
                    skippedPaths,
                    () => _stopRequested,
                    UI_ProtectSystemFiles.Checked);

                Task linkUiTask = UpdateHardLinkUiAsync(linkBuilder);
                try
                {
                    await linkBuilder.BuildAsync(runCts.Token);
                }
                finally
                {
                    try { await linkUiTask; } catch { }
                }

                M_S_Stage.Text = "Writing HashList...";
                M_S_HLF.Text = "Processing...";

                if (File.Exists(savePath))
                    Util.EnsureNormalForReplace(savePath, protectSystem: false);

                await Task.Run(() => storageBuilder.WriteToFileAtomic(savePath));

                TryDeleteFile(saveTempPath);
                TryDeleteFile(saveNewPath);
                M_S_HLF.Text = "Done!";

                completed = true;
                M_S_Stage.Text = "Done.";
                Log("Done.");
            }
            catch (OperationCanceledException)
            {
                canceled = true;
                Log("Task stopped by user.");
            }
            catch (Exception ex)
            {
                Log("Task failed: " + ex);
                MessageBox.Show(
                    $"[Exception]\r\n{ex.Message}\r\n[InnerEx]\r\n{(ex.InnerException != null ? ex.InnerException.Message : string.Empty)}",
                    "Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                mftScan?.Dispose();
                diskScan?.Dispose();
                ioCounter?.Dispose();

                _isRunning = false;
                _stopRequested = false;
                _runCts = null;
                runCts?.Dispose();
                M_P.Enabled = M_T_Run.Enabled = true;

                TimeSpan elapsed = DateTime.Now - startedAt;
                Log($"Time elapsed : {elapsed}");

                if (completed)
                {
                    MessageBox.Show($"Done!\r\nElapsed time: {elapsed}", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (canceled)
                {
                    MessageBox.Show($"Task canceled.\r\nElapsed time: {elapsed}", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }

                M_S_Counter.Text = M_S_HardLinkCounter.Text = M_S_ShaCounter.Text = M_S_HLF.Text = M_S_Stage.Text = "Waiting...";
                TryFinishClose();
            }
        }

        private void ProcessScanEntries(
            IScanResult scanResult,
            string hashRoot,
            HashStorageBuilder storageBuilder,
            HashSet<string> skippedPaths,
            HashProgress progress,
            string tempPath,
            CancellationToken cancellationToken)
        {
            long lastSavedAdded = 0;
            var sinceLastSave = Stopwatch.StartNew();

            foreach (ScanEntry entry in scanResult.EnumerateEntries())
            {
                ThrowIfStopped(cancellationToken);
                Interlocked.Increment(ref progress.Processed);

                if (storageBuilder.ContainsPath(entry.Path))
                {
                    skippedPaths.Add(entry.Path);
                    Interlocked.Increment(ref progress.Exists);
                    continue;
                }

                if (entry.IsDirectory)
                {
                    storageBuilder.AddDir(entry.Path);
                    Interlocked.Increment(ref progress.Added);
                }
                else
                {
                    SHA256Calc? calc = null;

                    try
                    {
                        calc = new SHA256Calc(hashRoot, entry.Path, () => _stopRequested);
                        ReadOnlyMemory<byte> hash = calc.CalcSha256();
                        storageBuilder.AddFile(hash.Span, entry.Path, calc.GetFileLen());
                        Interlocked.Increment(ref progress.Added);
                    }
                    catch (TaskCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref progress.Errors);
                        Log($"SHA256 Error: {ex.GetType().Name} '{ex.Message}'");
                    }
                    finally
                    {
                        calc?.Dispose();
                    }
                }

                long added = Volatile.Read(ref progress.Added);
                long sinceSave = added - lastSavedAdded;

                if (sinceSave >= AutoSaveForceEntries ||
                    (sinceSave >= AutoSaveMinEntries && sinceLastSave.Elapsed >= TimeSpan.FromSeconds(30)))
                {
                    ThrowIfStopped(cancellationToken);
                    Volatile.Write(ref progress.HlfStatus, "Writing temp...");
                    storageBuilder.WriteToFile(tempPath);
                    lastSavedAdded = added;
                    sinceLastSave.Restart();
                    Volatile.Write(ref progress.HlfStatus, $"Written temp file (+{lastSavedAdded})");
                }
            }
        }

        private async Task UpdateDiskScanUiAsync(DiskScan diskScan)
        {
            while (!diskScan.IsCompleted && !diskScan.IsFaulted && !diskScan.IsPaused)
            {
                M_S_Counter.Text = FormatDiskScanCounter(diskScan);

                if (_stopRequested)
                {
                    await diskScan.Pause();
                    break;
                }

                await Task.Delay(500);
            }

            M_S_Counter.Text = FormatDiskScanCounter(diskScan);

            if (diskScan.IsCompleted)
            {
                Log($"Scan finished:\r\n{diskScan.Count()}\r\n({diskScan.FileCount()} Files, {diskScan.DirectoryCount()} Folders)");
            }
        }

        private static string FormatDiskScanCounter(DiskScan diskScan)
        {
            return $"{diskScan.Count()}\r\n({diskScan.FileCount()} Files, {diskScan.DirectoryCount()} Folders)";
        }

        private async Task UpdateHashProgressUiAsync(HashProgress progress, IoCounter ioCounter)
        {
            while (Volatile.Read(ref progress.Finished) == 0)
            {
                M_S_ShaCounter.Text = $"{Volatile.Read(ref progress.Processed)} / {progress.Total} , {Volatile.Read(ref progress.Errors)} errors";
                M_S_Stage.Text = $"Calculating SHA-256...\r\nSkip : {Volatile.Read(ref progress.Exists)}\r\nProcessRead: {Util.ToMBpsString(ioCounter.ReadSpeed)}";
                M_S_HLF.Text = Volatile.Read(ref progress.HlfStatus);
                await Task.Delay(500);
            }

            M_S_ShaCounter.Text = $"{Volatile.Read(ref progress.Processed)} / {progress.Total} , {Volatile.Read(ref progress.Errors)} errors";
            M_S_Stage.Text = $"Calculating SHA-256...\r\nSkip : {Volatile.Read(ref progress.Exists)}\r\nProcessRead: {Util.ToMBpsString(ioCounter.ReadSpeed)}";
            M_S_HLF.Text = Volatile.Read(ref progress.HlfStatus);
        }

        private async Task UpdateHardLinkUiAsync(NtfsHardLinkBuilder builder)
        {
            while (!builder.IsCompleted)
            {
                HardLinkBuilderSnapshot snapshot = builder.GetSnapshot();
                ShowHardLinkSnapshot(builder, snapshot);
                await Task.Delay(500);
            }

            HardLinkBuilderSnapshot finalSnapshot = builder.GetSnapshot();
            ShowHardLinkSnapshot(builder, finalSnapshot);
            Log($"Create hardlink finished:\r\nCreated {finalSnapshot.LinkCreatedCount} , {finalSnapshot.LinkFailedCount} errors\r\nSHA-256 Entry {finalSnapshot.EntryProcessedCount}\r\nSkip {finalSnapshot.LinkSkippedCount}");
        }

        private void ShowHardLinkSnapshot(NtfsHardLinkBuilder builder, HardLinkBuilderSnapshot snapshot)
        {
            M_S_HardLinkCounter.Text = $"Created {snapshot.LinkCreatedCount} , {snapshot.LinkFailedCount} errors";
            M_S_Stage.Text = $"Creating hardlink...\r\nCreate {snapshot.LinkCreatedCount}\r\nSHA-256 Entry {snapshot.EntryProcessedCount}\r\nSkip {snapshot.LinkSkippedCount}";

            foreach (string error in builder.DrainErrors())
                Log(error);
        }

        private void OnMftStats(ScanStats stats)
        {
            if (IsDisposed || Disposing || !IsHandleCreated || !_isRunning)
                return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action<ScanStats>(OnMftStats), stats);
                }
                catch
                {
                }

                return;
            }

            M_S_Counter.Text = FormatMftCounter(stats);
            M_S_Stage.Text = FormatMftStage(stats);
        }

        private static string FormatMftCounter(ScanStats stats)
        {
            return $"{stats.ReturnedCount} ({stats.FilteredCount} Filtered)\r\n({stats.ReturnedFileCount} Files, {stats.ReturnedDirectoryCount} Folders)";
        }

        private static string FormatMftStage(ScanStats stats)
        {
            return $"Scanning disk...\r\nElapsed {stats.Elapsed}\r\nRAW T{stats.RawNodeCount}/F{stats.FileCount}/D{stats.DirectoryCount}\r\nMissing Parent {stats.ParentMissingCount}/No Path {stats.NoPathCount}";
        }

        private void ThrowIfStopped(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_stopRequested)
                throw new OperationCanceledException();
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return;

                try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                File.Delete(path);
            }
            catch
            {
            }
        }

        private static bool IsPathInside(string path, string root)
        {
            try
            {
                string fullPath = Path.GetFullPath(path);
                string fullRoot = Path.GetFullPath(root);
                string rootWithSeparator = Path.EndsInDirectorySeparator(fullRoot)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;

                return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                       fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private sealed class HashProgress(long total)
        {
            public readonly long Total = total;
            public long Processed;
            public long Exists;
            public long Errors;
            public long Added;
            public int Finished;
            public string HlfStatus = string.Empty;
        }

        #endregion

        #region Search

        private void V_S_Mode_Click(object? sender, EventArgs e)
        {
            _searchMode = _searchMode switch
            {
                SearchMode.CaseSensitive => SearchMode.Wildcard,
                SearchMode.Wildcard => SearchMode.Regex,
                _ => SearchMode.CaseSensitive
            };

            UpdateModeButton();
        }

        private void UpdateModeButton()
        {
            V_S_Mode.Text = _searchMode switch
            {
                SearchMode.Wildcard => "*",
                SearchMode.Regex => "R",
                _ => "C"
            };
        }

        private async void V_S_Search_Click(object? sender, EventArgs e)
        {
            await StartSearchAsync();
        }

        private async void V_S_Keywords_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
                return;

            e.SuppressKeyPress = true;
            await StartSearchAsync();
        }

        private async Task StartSearchAsync()
        {
            if (Interlocked.Exchange(ref _isSearching, 1) != 0)
                return;

            if (Volatile.Read(ref _isLoading) != 0 || Volatile.Read(ref _isSorting) != 0)
            {
                Volatile.Write(ref _isSearching, 0);
                MessageBox.Show("Another operation is still running, please wait.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_searchers.Count == 0)
            {
                Volatile.Write(ref _isSearching, 0);
                MessageBox.Show("No loaded HashList file, please check.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SearchQuery query;
            try
            {
                query = SearchQuery.Parse(V_S_Keywords.Text, _searchMode);
            }
            catch (FormatException ex)
            {
                Volatile.Write(ref _isSearching, 0);
                MessageBox.Show(ex.Message, "Invalid search expression", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var cts = new CancellationTokenSource();
            _searchCts = cts;

            try
            {
                V_S.Enabled = false;
                V_S_Result.Enabled = false;
                ShowTabLoading(Page_View, cts, "Searching...");

                HashListSearcher[] searchers = [.. _searchers];
                SearchExecutionResult result = await Task.Run(
                    () => ExecuteSearch(searchers, query, cts.Token),
                    cts.Token);

                _rows = result.Rows;
                _tmpTotalSize = result.TotalSize;
                _tmpResultCount = _rows.Count;

                V_S_Result.VirtualListSize = _rows.Count;
                V_S_Result.Invalidate();
                ShowSResultsInfo();
            }
            catch (OperationCanceledException)
            {
                Log("Search canceled.");
            }
            catch (Exception ex)
            {
                Log("Search failed: " + ex);
            }
            finally
            {
                HideTabLoading();
                V_S.Enabled = true;
                V_S_Result.Enabled = true;
                _searchCts = null;
                cts.Dispose();
                Volatile.Write(ref _isSearching, 0);
                TryFinishClose();
            }
        }

        private static SearchExecutionResult ExecuteSearch(
            HashListSearcher[] searchers,
            SearchQuery query,
            CancellationToken cancellationToken)
        {
            var rows = new List<HashRow>();
            ulong totalSize = 0;
            int checkCounter = 0;

            foreach (HashListSearcher searcher in searchers)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string root = Path.GetFileName(searcher.GetName());
                if (string.IsNullOrEmpty(root))
                    root = "HashList";

                foreach (HashListSearcher.HashPathPair pair in searcher.Search(query, cancellationToken))
                {
                    if ((++checkCounter & 0x0FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    string relativePath = pair.Path.ToString();
                    string displayPath = Path.Combine(root, relativePath);

                    rows.Add(new HashRow(pair.Hash, displayPath, pair.Size));
                    totalSize += pair.Size;
                }
            }

            return new SearchExecutionResult(rows, totalSize);
        }

        private readonly record struct SearchExecutionResult(List<HashRow> Rows, ulong TotalSize);

        private void ShowSResultsInfo()
        {
            V_ResultsC.Text = $"Results: {_tmpResultCount:N0} ({_tmpTotalSize:N0} B, {Util.FormatBytes(_tmpTotalSize, UI_IsIEC.Checked)})";
        }

        private async Task LoadAllHLF()
        {
            if (Interlocked.Exchange(ref _isLoading, 1) != 0)
                return;

            if (Volatile.Read(ref _isSearching) != 0 || Volatile.Read(ref _isSorting) != 0)
            {
                Volatile.Write(ref _isLoading, 0);
                MessageBox.Show("Another operation is still running, please wait.", "Warn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var cts = new CancellationTokenSource();
            _loadCts = cts;

            try
            {
                V_S.Enabled = false;
                V_S_Result.Enabled = false;
                ShowTabLoading(Page_View, cts, "Loading HashLists...");

                string[] paths = _hlfPaths
                    .Where(static p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var loaded = new List<HashListSearcher>(paths.Length);
                int index = 0;

                foreach (string path in paths)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    UpdateLoadingText($"Loading {++index}/{paths.Length}: {Path.GetFileName(path)}");

                    try
                    {
                        loaded.Add(await HashListSearcher.OpenAsync(path, cts.Token));
                        Log($"Loaded HashList: {path}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log($"Failed to load HashList '{path}': {ex.Message}");
                    }
                }

                _searchers = loaded;
                V_S_HLFPath.Text = string.Join("|", paths);

                ulong hashCount = 0;
                ulong fileCount = 0;

                foreach (HashListSearcher searcher in _searchers)
                {
                    HashListSearcher.HashListInfo info = searcher.GetCounts();
                    hashCount += (ulong)info.HashCount;
                    fileCount += (ulong)info.FileCount;
                }

                V_Count.Text = $"Loaded {hashCount:N0} hashes and {fileCount:N0} items";
            }
            catch (OperationCanceledException)
            {
                Log("HashList load canceled.");
            }
            catch (Exception ex)
            {
                Log("HashList load failed: " + ex);
            }
            finally
            {
                HideTabLoading();
                V_S.Enabled = true;
                V_S_Result.Enabled = true;
                _loadCts = null;
                cts.Dispose();
                Volatile.Write(ref _isLoading, 0);
                TryFinishClose();
            }
        }

        private async void V_S_HLFPath_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
                return;

            e.SuppressKeyPress = true;
            _hlfPaths = V_S_HLFPath.Text
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            await LoadAllHLF();
        }

        private async Task<bool> SelectAndLoadHashListsAsync()
        {
            using var dialog = new OpenFileDialog();
            dialog.Filter = "HashList Format (*.hlf)|*.hlf|All (*.*)|*.*";
            dialog.DefaultExt = "hlf";
            dialog.AddExtension = true;
            dialog.CheckFileExists = true;
            dialog.CheckPathExists = true;
            dialog.Multiselect = true;
            dialog.ValidateNames = true;

            if (dialog.ShowDialog(this) != DialogResult.OK)
                return false;

            _hlfPaths = [.. dialog.FileNames];
            V_S_HLFPath.Text = string.Join("|", _hlfPaths);
            TabCtrl.SelectedIndex = 1;
            await LoadAllHLF();
            return true;
        }

        private async void button1_Click(object sender, EventArgs e)
        {
            await SelectAndLoadHashListsAsync();
        }

        private async void openHashListToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (await SelectAndLoadHashListsAsync())
                TabCtrl.SelectedIndex = 1;
        }

        private void UI_IsIEC_Click(object sender, EventArgs e)
        {
            V_S_Result.Invalidate();
            ShowSResultsInfo();
        }

        private void UI_ViewKBOnly_Click(object sender, EventArgs e)
        {
            V_S_Result.Invalidate();
            ShowSResultsInfo();
        }

        private void UI_ProtectSystemFiles_Click(object sender, EventArgs e)
        {
            Log(UI_ProtectSystemFiles.Checked
                ? "System file protection enabled."
                : "System file protection disabled; SYSTEM attribute may be cleared during hardlink replacement.");
        }

        private bool TryGetSelectedRow(out HashRow row)
        {
            if (V_S_Result.SelectedIndices.Count == 0)
            {
                row = default;
                return false;
            }

            int index = V_S_Result.SelectedIndices[0];
            if (index < 0 || index >= _rows.Count)
            {
                row = default;
                return false;
            }

            row = _rows[index];
            return true;
        }

        private void CopyToClipboard(string text, string label)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (Exception ex)
            {
                Log($"Clipboard error ({label}) : {ex.Message}");
            }
        }

        private void T_Copy_Click(object sender, EventArgs e)
        {
            if (!TryGetSelectedRow(out HashRow row))
                return;

            CopyToClipboard(
                $"{row.Hash}\t{row.DisplayPath}\t{row.GetSizeDisplay(UI_ViewKBOnly.Checked, UI_IsIEC.Checked)}",
                "row");
        }

        private void T_CopyHash_Click(object sender, EventArgs e)
        {
            if (TryGetSelectedRow(out HashRow row))
                CopyToClipboard(row.Hash.ToString(), "hash");
        }

        private void T_CopyPath_Click(object sender, EventArgs e)
        {
            if (TryGetSelectedRow(out HashRow row))
                CopyToClipboard(row.DisplayPath, "path");
        }

        private void T_CopySize_Click(object sender, EventArgs e)
        {
            if (TryGetSelectedRow(out HashRow row))
                CopyToClipboard(row.GetSizeDisplay(UI_ViewKBOnly.Checked, UI_IsIEC.Checked), "size");
        }

        private void T_CopySizeRaw_Click(object sender, EventArgs e)
        {
            if (TryGetSelectedRow(out HashRow row))
                CopyToClipboard(row.SizeBytes.ToString(), "size (raw)");
        }

        #endregion

        #region Misc UI

        private void M_P_SelectRootPath_Click(object sender, EventArgs e)
        {
            using var dialog = new FolderBrowserDialog();
            dialog.ShowNewFolderButton = true;

            if (dialog.ShowDialog() == DialogResult.OK)
                M_P_RootPath.Text = dialog.SelectedPath;
        }

        private void M_P_SelectSavePath_Click(object sender, EventArgs e)
        {
            using var dialog = new SaveFileDialog();
            dialog.Title = "Save HashList file";
            dialog.Filter = "HashList Format (*.hlf)|*.hlf|All (*.*)|*.*";
            dialog.DefaultExt = "hlf";
            dialog.AddExtension = true;
            dialog.OverwritePrompt = true;
            dialog.FileName = "New List.hlf";

            if (dialog.ShowDialog(this) == DialogResult.OK)
                M_P_SavePath.Text = dialog.FileName;
        }

        private void M_T_Stop_Click(object sender, EventArgs e)
        {
            if (!_isRunning)
                return;

            DialogResult dr = MessageBox.Show(
                "Stop task?\r\nCan not resume!",
                "Info",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (dr == DialogResult.Yes)
            {
                _stopRequested = true;
                _runCts?.Cancel();
            }
        }

        private void M_S_LogClear_Click(object sender, EventArgs e)
        {
            lock (_logLock)
                _pendingLog.Clear();

            M_S_Log.Clear();
        }

        private void runAsAdministratorToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (!Util.RestartAsAdministrator(M_P_RootPath.Text))
            {
                MessageBox.Show(
                    "Failed to restart as administrator. The UAC prompt may have been canceled.",
                    "Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }

            Environment.Exit(0);
        }

        private void registerFileAssociationToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (FileAssociationHelper.RegisterFileAssociation())
            {
                MessageBox.Show("File association for .hlf has been registered.", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show("Failed to register file association.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Log(string msg)
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}\r\n";

            lock (_logLock)
            {
                _pendingLog.Append(line);

                if (_pendingLog.Length > MaxLogChars)
                    _pendingLog.Remove(0, _pendingLog.Length - MaxLogChars / 2);
            }
        }

        private void FlushLog()
        {
            string text;

            lock (_logLock)
            {
                if (_pendingLog.Length == 0)
                    return;

                text = _pendingLog.ToString();
                _pendingLog.Clear();
            }

            if (IsDisposed || Disposing || !IsHandleCreated)
                return;

            if (text.Length > MaxLogChars / 2)
                text = text[^(MaxLogChars / 2)..];

            if (M_S_Log.TextLength + text.Length > MaxLogChars)
            {
                string current = M_S_Log.Text;
                int keep = MaxLogChars / 2;
                M_S_Log.Text = current.Length > keep ? current[^keep..] : current;
            }

            M_S_Log.AppendText(text);
        }

        private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                if (_isRunning)
                {
                    DialogResult result = MessageBox.Show(
                        "Are you sure you want to close this window?\r\nThe current task will be stopped.",
                        "Warn",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);

                    if (result == DialogResult.No)
                    {
                        e.Cancel = true;
                        return;
                    }

                    e.Cancel = true;
                    _closeAfterCurrent = true;
                    _stopRequested = true;
                    return;
                }

                if (Volatile.Read(ref _isSearching) != 0 ||
                    Volatile.Read(ref _isLoading) != 0 ||
                    Volatile.Read(ref _isSorting) != 0)
                {
                    e.Cancel = true;
                    _closeAfterCurrent = true;
                    CancelActiveOperations();
                    return;
                }
            }
        }

        private void Form1_FormClosed(object? sender, FormClosedEventArgs e)
        {
            CancelActiveOperations();
            _logFlushTimer?.Stop();
            _logFlushTimer?.Dispose();
            _searchCts?.Dispose();
            _loadCts?.Dispose();
            _sortCts?.Dispose();
            _runCts?.Dispose();
        }

        private void CancelActiveOperations()
        {
            _stopRequested = true;
            _runCts?.Cancel();
            _searchCts?.Cancel();
            _loadCts?.Cancel();
            _sortCts?.Cancel();
        }

        private void TryFinishClose()
        {
            if (!_closeAfterCurrent)
                return;

            if (_isRunning ||
                Volatile.Read(ref _isSearching) != 0 ||
                Volatile.Read(ref _isLoading) != 0 ||
                Volatile.Read(ref _isSorting) != 0)
            {
                return;
            }

            _closeAfterCurrent = false;
            Close();
        }

        #endregion
    }
}
