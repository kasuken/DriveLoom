using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DriveLoom.Core;
using DriveLoom.Local;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DriveLoom.App;

public partial class MainWindow : Window
{
    private readonly DiskScanner scanner = new();
    private readonly LocalLedger ledger;
    private RecoveryVault Vault => new(Path.Combine(ledger.DirectoryPath, "Recovery"));
    private string BackupDirectory => Path.Combine(ledger.DirectoryPath, "SessionBackups");
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromHours(1) };
    private Forms.NotifyIcon? tray;
    private CancellationTokenSource? scanning;
    private ScanResult? result;
    private SpaceRequest? request;
    private FindingRow[] rows = [];
    private bool sample, busy, resultsStale, closed;
    private readonly FrameworkElement[] pages;

    public MainWindow() : this(LocalLedger.DefaultDirectory) { }

    internal MainWindow(string stateDirectory)
    {
        ledger = new LocalLedger(stateDirectory);
        InitializeComponent();
        pages = [MapPage, FindingsPage, DuplicatesPage, GrowthPage, RecoveryPage, AssistantPage];
        Tiles.Changed += (node, back, detail) =>
        {
            UpButton.IsEnabled = back;
            MapHeading.Text = node?.Name;
            MapDetail.Text = detail;
        };
        timer.Tick += ScheduledScan;
        Nav.SelectedIndex = 0;
        ApplyFilters();
        DuplicateInfo.Text = "Choose Find duplicates before scanning to compare file contents.";
    }

    private async void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (pages == null || Nav.SelectedIndex < 0) return;
        for (int i = 0; i < pages.Length; i++) pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = ((ListBoxItem)Nav.SelectedItem).Content.ToString();
        Eyebrow.Text = $"{Nav.SelectedIndex + 1:00}  /  WORKSPACE";
        if (Nav.SelectedIndex == 4) await Guard(RefreshRecovery);
        if (Nav.SelectedIndex == 5) await Guard(ReadInbox);
    }

    private async void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose a local folder to map", Multiselect = false };
        if (picker.ShowDialog(this) == true) await Scan(picker.FolderName);
    }

    private async void Rescan(object sender, RoutedEventArgs e)
    {
        if (!sample && result != null) await Scan(result.Root);
    }

    internal async Task Scan(string root)
    {
        if (busy) return;
        using var cts = new CancellationTokenSource();
        scanning = cts;
        SetBusy(true);
        StatusLine.Text = "Mapping the selected folder. Protected and unavailable entries are skipped.";
        try
        {
            bool hashes = HashBox.IsChecked == true;
            var scan = await scanner.ScanAsync(root, new ScanOptions(hashes), cts.Token);
            if (closed) return;
            DisplayScan(scan, false, hashes);
            if (scan.FileCount == 0 && scan.Skipped != 0)
            {
                StatusLine.Text = "No readable files. The folder is protected, unavailable or contains only skipped entries. No growth measurement saved.";
                return;
            }
            var measures = await Task.Run(() => ledger.Measure(scan.Root, scan.Tree.Bytes, scan.FileCount, scan.Skipped));
            GrowthGrid.ItemsSource = measures.Select((m, i) => new
            {
                Time = m.Time.LocalDateTime.ToString("g"), Size = Display.Bytes(m.Bytes), m.Files, m.Skipped,
                Change = i == 0 ? "—" : (m.Bytes > measures[i - 1].Bytes ? "+" : "") + Display.Bytes(m.Bytes - measures[i - 1].Bytes)
            }).Reverse().ToArray();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        { StatusLine.Text = "Scan cancelled. No new measurement was saved."; }
        catch (Exception ex) when (Expected(ex)) { Report(ex); }
        finally { scanning = null; SetBusy(false); }
    }

    private void DisplayScan(ScanResult scan, bool demo, bool hashes)
    {
        (result, sample, resultsStale) = (scan, demo, false);
        ScopeLabel.Text = demo ? "Sample workspace  /  illustrative data" : scan.Root;
        ScopeLabel.ToolTip = ScopeLabel.Text;
        Welcome.Visibility = Visibility.Collapsed;
        Tiles.Show(scan.Tree);
        SizeMetric.Text = Display.Bytes(scan.Tree.Bytes);
        FileMetric.Text = scan.FileCount.ToString("N0");
        FindingMetric.Text = scan.Findings.Count.ToString("N0");
        var protectedDuplicates = scan.Duplicates.SelectMany(set => set.Copies.Prepend(set.Keeper)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        rows = scan.Findings.Select(f => new FindingRow(f, Path.GetRelativePath(scan.Root, f.Path),
                !demo && f.CanReview && !protectedDuplicates.Contains(f.Path)))
            .OrderByDescending(f => f.Bytes).ToArray();
        ApplyFilters();
        DupGrid.ItemsSource = scan.Duplicates.SelectMany(d => d.Copies.Select(copy => new
        {
            Keeper = Path.GetRelativePath(scan.Root, d.Keeper), Copy = Path.GetRelativePath(scan.Root, copy),
            Size = Display.Bytes(d.BytesPerFile)
        })).ToArray();
        DuplicateInfo.Text = !hashes ? "Hash comparison was off for this scan. Select Find duplicates and rescan."
            : $"{scan.Duplicates.Count:N0} matching groups. Both the keeper and matches are inspection-only.";
        GrowthGrid.ItemsSource = null;
        StatusLine.Text = demo ? "Sample map · nothing was read from disk. Choose a folder for a real scan."
            : $"Scan complete · {scan.FileCount:N0} files · {scan.Skipped:N0} skipped entries or reads.";
    }

    private void LoadSample(object sender, RoutedEventArgs e) => DisplayScan(SampleMap.Create(), true, false);
    private void CancelScan(object sender, RoutedEventArgs e) => scanning?.Cancel();
    private void MapUp(object sender, RoutedEventArgs e) => Tiles.Up();
    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilters();

    private void ApplyFilters()
    {
        if (FindingsGrid == null) return;
        string filter = FilterBox.Text.Trim();
        FindingsGrid.ItemsSource = rows.Where(r => (EligibleOnly.IsChecked != true || r.Reviewable || r.CanCompress)
            && (r.Relative.Contains(filter, StringComparison.OrdinalIgnoreCase) || r.Category.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
        FindingSelected(this, null);
    }

    private void FindingSelected(object sender, SelectionChangedEventArgs? e)
    {
        if (FindingsGrid == null || StageButton == null) return;
        var row = FindingsGrid.SelectedItem as FindingRow;
        FindingDetail.Text = row?.Item.Explanation ?? (rows.Length == 0 ? "No findings to display." : "Select an item for its local explanation.");
        StageButton.IsEnabled = !busy && !resultsStale && row?.Reviewable == true;
        OutlineButton.Visibility = BackupButton.Visibility = !sample && row != null && SessionOutline.Supports(row.Item.Path) ? Visibility.Visible : Visibility.Collapsed;
        RevealButton.IsEnabled = !sample && row != null;
        bool package = !sample && row?.CanCompress == true;
        OptimizeButton.Visibility = ExpandButton.Visibility = package ? Visibility.Visible : Visibility.Collapsed;
        OptimizeButton.IsEnabled = ExpandButton.IsEnabled = !busy && !resultsStale;
    }

    private async void Reveal(object sender, RoutedEventArgs e)
    {
        if (sample || FindingsGrid.SelectedItem is not FindingRow row) return;
        await Guard(() =>
        {
            if (!File.Exists(row.Item.Path) && !Directory.Exists(row.Item.Path))
                throw new IOException("The item is no longer present. Rescan the folder.");
            // Ask Explorer to select the item, never execute a discovered file.
            using var explorer = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { UseShellExecute = false, Arguments = $"/select,\"{row.Item.Path}\"" });
            return Task.CompletedTask;
        });
    }

    private async void CompressPackage(object sender, RoutedEventArgs e) => await SetCompression(true);
    private async void ExpandPackage(object sender, RoutedEventArgs e) => await SetCompression(false);
    private async Task SetCompression(bool compress)
    {
        if (busy || sample || resultsStale || FindingsGrid.SelectedItem is not FindingRow row || !PackageCompression.IsPackageAsset(row.Item.Path)) return;
        string operation = compress ? "Apply NTFS compression to" : "Remove NTFS compression from";
        if (!Confirm($"{operation} this package assembly?\n\n{row.Item.Path}\n\nThe file stays in place. Compression may save disk allocation; removing it requires free space.")) return;
        SetBusy(true);
        await Guard(async () =>
        {
            long delta = await PackageCompression.SetAsync(row.Item.Path, row.Bytes, compress);
            StatusLine.Text = delta >= 0 ? $"NTFS operation complete · {Display.Bytes(delta)} less disk allocation." : $"NTFS operation complete · {Display.Bytes(-delta)} more disk allocation.";
        });
        SetBusy(false);
    }

    private async void PreviewOutline(object sender, RoutedEventArgs e)
    {
        if (sample || busy || result == null || FindingsGrid.SelectedItem is not FindingRow row) return;
        var root = result.Root;
        await Guard(async () =>
        {
            var outline = await SessionOutline.ReadAsync(root, row.Item.Path);
            if (!closed) MessageBox.Show(this, outline.ToString(), "DriveLoom · Private session outline", MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async void BackupSession(object sender, RoutedEventArgs e)
    {
        if (busy || sample || result == null || FindingsGrid.SelectedItem is not FindingRow row || !SessionOutline.Supports(row.Item.Path)) return;
        if (!Confirm("Create an encrypted backup of this complete session (up to 16 MiB)?\n\nUnlike the outline, this includes prompts and secrets. The copy is protected for your Windows account. The original stays in place.")) return;
        string root = result.Root;
        SetBusy(true);
        await Guard(async () =>
        {
            string path = await Task.Run(() => new SessionBackup(BackupDirectory).Create(root, row.Item.Path));
            StatusLine.Text = $"Encrypted session copy saved: {Path.GetFileName(path)}. Restore it from Recovery.";
        });
        SetBusy(false);
    }

    private async void RestoreBackup(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var picker = new OpenFileDialog { Title = "Choose an encrypted DriveLoom session backup",
            InitialDirectory = BackupDirectory, Filter = "DriveLoom session backup (*.dlbackup)|*.dlbackup" };
        if (picker.ShowDialog(this) != true || !Confirm("Write the complete decrypted session to a new file under DriveLoom's local SessionBackups directory?\n\nThe plaintext copy may contain secrets. No original file is replaced.")) return;
        SetBusy(true);
        await Guard(async () =>
        {
            var path = await Task.Run(() => new SessionBackup(BackupDirectory).RestoreCopy(picker.FileName));
            StatusLine.Text = $"Verified and restored a new plaintext copy: {path}";
        });
        SetBusy(false);
    }

    private async void OpenIndexSettings(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        using var settings = Process.Start(new ProcessStartInfo("ms-settings:search-windows") { UseShellExecute = true });
        return Task.CompletedTask;
    });

    private async void Stage(object sender, RoutedEventArgs e)
    {
        if (busy || sample || resultsStale || result == null || FindingsGrid.SelectedItem is not FindingRow { Reviewable: true } row) return;
        var root = result.Root;
        if (!Confirm($"Move this generated file to DriveLoom's recovery vault?\n\n{row.Item.Path}\n{row.Size}\n\nYou can restore it later. Moving alone does not increase free space.")) return;
        SetBusy(true);
        bool moved = false;
        try
        {
            await Vault.StageAsync(root, row.Item.Path, row.Bytes);
            resultsStale = true;
            moved = true;
            StatusLine.Text = "Moved to Recovery. Refreshing the map...";
        }
        catch (Exception ex) when (Expected(ex)) { Report(ex); }
        finally { SetBusy(false); }
        if (moved && !closed) await Scan(root);
    }

    private async Task RefreshRecovery()
    {
        var list = await Task.Run(() => Vault.List());
        RecoveryGrid.ItemsSource = list.OrderByDescending(x => x.StagedAt).Select(x => new RecoveryRow(x)).ToArray();
    }

    private void RecoverySelected(object sender, SelectionChangedEventArgs? e) =>
        RestoreButton.IsEnabled = !busy && RecoveryGrid.SelectedItem is RecoveryRow { Entry.Restored: false };

    private async void Restore(object sender, RoutedEventArgs e)
    {
        if (busy || RecoveryGrid.SelectedItem is not RecoveryRow { Entry.Restored: false } row
            || !Confirm($"Restore this file to its original path?\n\n{row.Entry.OriginalPath}\n\nAn existing file will not be overwritten.")) return;
        SetBusy(true);
        await Guard(async () =>
        {
            await Vault.RestoreAsync(row.Entry.Id);
            resultsStale = true;
            StatusLine.Text = "Restored. Rescan to update the storage map.";
            await RefreshRecovery();
        });
        SetBusy(false);
    }

    private void SetBusy(bool value)
    {
        busy = value;
        FolderButton.IsEnabled = HashBox.IsEnabled = SampleButton.IsEnabled = !value;
        RescanButton.IsEnabled = !value && !sample && result != null;
        CancelButton.Visibility = scanning != null ? Visibility.Visible : Visibility.Collapsed;
        BusyBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        FindingSelected(this, null);
        RecoverySelected(this, null);
    }

    private async void RefreshInbox(object sender, RoutedEventArgs e) => await Guard(ReadInbox);
    private async Task ReadInbox()
    {
        request = null;
        ReviewRequestButton.IsEnabled = DismissButton.IsEnabled = false;
        request = await Task.Run(ledger.Pending);
        RequestLabel.Text = request == null ? "No pending request. The optional MCP bridge can ask for a byte target, never a path or a file operation."
            : $"An agent requested a review for {Display.Bytes(request.Bytes)} at {request.Created.LocalDateTime:g}. No files have been selected or moved.";
        ReviewRequestButton.IsEnabled = DismissButton.IsEnabled = request != null;
    }
    private async void ReviewRequest(object sender, RoutedEventArgs e) => await ResolveRequest(true);
    private async void DismissRequest(object sender, RoutedEventArgs e) => await ResolveRequest(false);
    private async Task ResolveRequest(bool review)
    {
        if (request is not { } target) return;
        await Guard(async () =>
        {
            await Task.Run(() => ledger.Resolve(target, review));
            await ReadInbox();
            if (review) { Nav.SelectedIndex = 1; EligibleOnly.IsChecked = true; ApplyFilters(); }
            StatusLine.Text = review ? "Request reviewed. Choose a folder and inspect individual findings; nothing has moved." : "Request dismissed.";
        });
    }

    private void ScheduleChanged(object sender, RoutedEventArgs e)
    {
        if (Scheduled.IsChecked == true) timer.Start(); else timer.Stop();
        StatusLine.Text = timer.IsEnabled ? "Hourly read-only rescans enabled for this session." : "Hourly rescans disabled.";
    }
    private async void ScheduledScan(object? sender, EventArgs e)
    {
        if (busy || sample || result == null || !timer.IsEnabled) return;
        await Guard(async () =>
        {
            if (Forms.SystemInformation.PowerStatus.PowerLineStatus != Forms.PowerLineStatus.Online
                || BuildIsActive())
            { StatusLine.Text = "Scheduled scan skipped: AC power unavailable or build tools active."; return; }
            await Scan(result.Root);
        });
    }
    private static bool BuildIsActive()
    {
        foreach (var name in new[] { "MSBuild", "dotnet", "devenv", "cargo", "rustc", "node", "com.docker.backend" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length > 0) return true;
        }
        return false;
    }
    private void SendToTray(object sender, RoutedEventArgs e)
    {
        if (tray == null)
        {
            var resource = Application.GetResourceStream(new Uri("driveloom.ico", UriKind.Relative))!;
            using var stream = resource.Stream;
            using var icon = new System.Drawing.Icon(stream);
            tray = new Forms.NotifyIcon { Icon = (System.Drawing.Icon)icon.Clone(), Text = "DriveLoom - double-click to open",
                ContextMenuStrip = new Forms.ContextMenuStrip() };
            tray.DoubleClick += (_, _) => ReturnFromTray();
            tray.ContextMenuStrip.Items.Add("Open DriveLoom", null, (_, _) => ReturnFromTray());
            tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => Close());
        }
        tray.Visible = true;
        Hide();
    }
    private void ReturnFromTray() { Show(); WindowState = WindowState.Normal; Activate(); if (tray != null) tray.Visible = false; }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (busy && scanning == null) { e.Cancel = true; StatusLine.Text = "Wait for the recovery operation before closing."; }
        else { closed = true; scanning?.Cancel(); timer.Stop(); }
        base.OnClosing(e);
    }
    protected override void OnClosed(EventArgs e)
    {
        if (tray != null) { tray.Visible = false; tray.Icon?.Dispose(); tray.ContextMenuStrip?.Dispose(); tray.Dispose(); }
        base.OnClosed(e);
    }
    private bool Confirm(string message) => MessageBox.Show(this, message, "DriveLoom · Review operation",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or JsonException or NotSupportedException or Win32Exception or CryptographicException or System.Security.SecurityException;
    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (Expected(ex)) { Report(ex); }
    }
    private void Report(Exception ex) => StatusLine.Text = "Could not complete the operation: " + ex.Message;
}
