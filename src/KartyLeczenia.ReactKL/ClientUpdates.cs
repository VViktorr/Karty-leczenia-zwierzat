using System.Security.Cryptography;
using System.Security.Principal;
using KartyLeczenia;

namespace KartyLeczenia.ReactKL;

internal static class ClientUpdates
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KartyLeczenia");
    private static readonly string Preference = Path.Combine(Folder, "update-mode.txt");

    internal static bool Elevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static string Mode()
    {
        try
        {
            if (File.Exists(Preference))
            {
                string mode = File.ReadAllText(Preference).Trim();
                if (mode is "exit" or "ask" or "manual") return mode;
            }
        }
        catch (Exception ex) { CrashLog.Write("ReactKL.Update.Preference", ex); }
        return "exit";
    }

    internal static void Save(string mode)
    {
        if (mode is not ("exit" or "ask" or "manual")) throw new ArgumentException("Nieznany tryb aktualizacji.");
        Directory.CreateDirectory(Folder);
        string temp = Preference + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, mode);
        File.Move(temp, Preference, true);
    }

    internal static FileStream Lock()
    {
        Directory.CreateDirectory(Folder);
        try { return File.Open(Path.Combine(Folder, "update.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException ex) { throw new InvalidOperationException("Inne okno Kart Leczenia już przygotowuje aktualizację.", ex); }
    }

    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string file = Path.Combine(Folder, "aktualizacje.log");
            if (File.Exists(file) && new FileInfo(file).Length > 512000) File.Move(file, file+".1", true);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch (Exception ex) { CrashLog.Write("ReactKL.Update.Log", ex); }
    }
}

internal sealed partial class ReactWindow
{
    private ReactUpdateInfo? offered;
    private Form? updateNotice;
    private ProgressBar? updateBar;
    private Label? updateCaption;
    private Task<string>? download;
    private CancellationTokenSource? downloadTimeout;
    private CancellationTokenSource? installCancel;
    private FileStream? updateLock;
    private bool atExit, restartAfterUpdate, startupHandled;
    private string updateMode = ClientUpdates.Mode();
    private string updateText = "";

    private void ProgressText(string text, int? percent = null)
    {
        updateText = text;
        if (updateCaption is { IsDisposed:false }) updateCaption.Text = text;
        if (updateBar is { IsDisposed:false })
        {
            updateBar.Style = percent.HasValue ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            updateBar.Value = Math.Clamp(percent ?? 0, 0, 100);
        }
    }

    private void ClearUpdate()
    {
        atExit = restartAfterUpdate = false;
        offered = null;
        updateText = "";
        updateNotice?.Dispose();
        updateNotice = null;
        var task = download;
        download = null;
        var timer = downloadTimeout;
        downloadTimeout = null;
        var held = updateLock;
        updateLock = null;
        timer?.Cancel();
        if (task is null) { timer?.Dispose(); held?.Dispose(); return; }
        bool keepInstaller=closingForUpdate;
        _ = task.ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully && !keepInstaller)
                ReactUpdateService.DeleteDownloadFolder(Path.GetDirectoryName(done.Result)!);
            _ = done.Exception;
            timer?.Dispose();
            held?.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Offer(ReactUpdateInfo release, bool schedule)
    {
        if (IsDisposed || Disposing || closingForUpdate || installingUpdate || treatmentDocument is not null) return;
        startupHandled = true;
        if (offered?.ReleaseId != release.ReleaseId || offered?.Sha256 != release.Sha256)
            ClearUpdate();
        offered ??= release;
        if (updateNotice is { IsDisposed:false })
        {
            updateNotice.Show();
            updateNotice.Activate();
            if (schedule) Schedule();
            return;
        }
        var box = new Form {
            Text = "Aktualizacja Kart Leczenia", StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = true,
            AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new Size(506, 184), ShowInTaskbar = true
        };
        updateNotice = box;
        var title = new Label { Left=16, Top=14, Width=470, Height=24,
            Text=$"Dostępna wersja {release.Version}   •   Obecna wersja {release.CurrentVersion}" };
        updateCaption = new Label { Left=16, Top=44, Width=474, Height=44 };
        updateBar = new ProgressBar { Left=16, Top=91, Width=474, Height=14 };
        var now = new Button { Left=16, Top=123, Width=150, Height=38, Text="Aktualizuj teraz" };
        var exit = new Button { Left=176, Top=123, Width=165, Height=38, Text="Przy zamykaniu" };
        var later = new Button { Left=351, Top=123, Width=139, Height=38, Text="Później" };
        box.Controls.AddRange([title,updateCaption,updateBar,now,exit,later]);
        box.AcceptButton = schedule ? exit : now;
        now.Click += (_,_) =>
        {
            if (backupRunning || restoreRunning || installingUpdate) return;
            if (treatmentWindows.Values.Any(w=>!w.IsDisposed))
            {
                MessageBox.Show(box,"Najpierw zapisz i zamknij otwarte karty leczenia.",box.Text);
                return;
            }
            if (MessageBox.Show(box,"Zapisałeś wszystkie zmiany? Program zamknie się na czas instalacji i uruchomi ponownie.",
                    box.Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes) return;
            restartAfterUpdate = true;
            box.Hide();
            BeginInvoke(new Action(Close));
        };
        exit.Click += (_,_) =>
        {
            if (atExit) box.Hide();
            else Schedule();
        };
        later.Click += (_,_) =>
        {
            if (installingUpdate)
            {
                installCancel?.Cancel();
                downloadTimeout?.Cancel();
                return;
            }
            ClientUpdates.Log("Odłożono aktualizację");
            ClearUpdate();
        };
        later.Name="later";
        box.FormClosing += (_,e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel=true;
            if (!installingUpdate) box.Hide();
        };
        ProgressText("Wybierz termin instalacji. Możesz dalej pracować.",0);
        box.Show(this);
        if (schedule) Schedule();
    }

    private void Schedule()
    {
        if (offered is null || installingUpdate || atExit) return;
        atExit = true;
        restartAfterUpdate = false;
        _ = BackgroundDownload(offered);
    }

    private Task<string> DownloadOnce(ReactUpdateInfo release)
    {
        if (download is not null) return download;
        updateLock = ClientUpdates.Lock();
        downloadTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var timeout = downloadTimeout;
        ProgressText("Pobieranie aktualizacji z SQL Server…");
        ClientUpdates.Log($"Pobieranie {release.Version}");
        return download = updates.Download(release,timeout.Token,percent=>
        {
            if (downloadTimeout!=timeout || IsDisposed) return;
            if (percent<0) ProgressText("Sprawdzanie sumy SHA-256 i wersji pliku…");
            else ProgressText($"Pobieranie {percent}%"+(atExit && !installingUpdate ? " • Instalacja przy zamykaniu. Możesz zamknąć to okno." : ""),percent);
        });
    }

    private async Task BackgroundDownload(ReactUpdateInfo release)
    {
        try
        {
            var task=DownloadOnce(release);
            await task;
            if (download!=task || installingUpdate || IsDisposed) return;
            ClientUpdates.Log($"Zweryfikowano {release.Version}");
            ProgressText("Pobrano. Instalacja przy zamykaniu bez ponownego uruchomienia. Możesz zamknąć to okno.",100);
        }
        catch (Exception ex)
        {
            if (installingUpdate || IsDisposed || !ReferenceEquals(offered,release) || !atExit) return;
            UpdateFailed(ex);
        }
    }

    private void UpdateFailed(Exception ex)
    {
        ClientUpdates.Log("Błąd aktualizacji: "+ex.Message);
        CrashLog.Write("ReactKL.Update",ex);
        ClearUpdate();
        MessageBox.Show(this,ex.Message+"\n\nPonów próbę w Ustawieniach → Aktualizacje.",
            "Aktualizacja Kart Leczenia",MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }

    // Called only after the user has accepted closing and the SQL backup decision.
    private async Task InstallOnClose(ReactUpdateInfo release, bool restart)
    {
        installingUpdate=true;
        using var cancel = new CancellationTokenSource();
        installCancel=cancel;
        web.Enabled=false;
        try
        {
            if (updateNotice is not {IsDisposed:false} box) throw new InvalidOperationException("Zamknięto okno aktualizacji.");
            foreach (var b in box.Controls.OfType<Button>())
            {
                b.Enabled=b.Name=="later";
                if (b.Enabled) b.Text="Anuluj";
            }
            box.ControlBox=false;
            box.WindowState=FormWindowState.Normal;
            box.Show();
            box.Activate();
            await Task.Yield();
            cancel.Token.ThrowIfCancellationRequested();
            var file=await DownloadOnce(release);
            cancel.Token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing) return;
            ProgressText("Ponowne sprawdzanie publikacji i pobranego pliku…");
            cancel.CancelAfter(TimeSpan.FromMinutes(2));
            var current=await updates.Check(cancel.Token);
            if (current is not { Newer:true } || current.ReleaseId!=release.ReleaseId ||
                current.Version!=release.Version || current.Sha256!=release.Sha256)
                throw new InvalidOperationException("Publikacja w SQL uległa zmianie. Sprawdź dostępne aktualizacje ponownie.");
            using var verified=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
            var digest=await SHA256.HashDataAsync(verified,cancel.Token);
            if (!CryptographicOperations.FixedTimeEquals(digest,Convert.FromHexString(release.Sha256)))
                throw new InvalidDataException("Plik instalatora uległ zmianie. Instalacja anulowana.");
            if (IsDisposed || Disposing) return;
            if (backupRunning || restoreRunning || treatmentWindows.Values.Any(w=>w.treatmentSaving))
                throw new InvalidOperationException("Zakończ operacje zapisu przed aktualizacją.");
            if (ClientUpdates.Elevated())
                throw new InvalidOperationException("Otwórz Karty Leczenia ze zwykłego skrótu bez uprawnień administratora.");
            cancel.Token.ThrowIfCancellationRequested();
            box.Controls["later"]!.Enabled=false;
            ProgressText("Uruchamianie instalatora. Potwierdź zgodę w oknie Windows.",100);
            box.Refresh();
            ClientUpdates.Log($"Uruchamianie {release.Version}, restart={restart}");
            ReactUpdateService.Start(file,restart);
            closingForUpdate=true;
            BeginInvoke(new Action(Close));
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                closeAfterVerifiedBackup=false;
                if (cancel.IsCancellationRequested && ex is OperationCanceledException)
                {
                    ClearUpdate();
                    ClientUpdates.Log("Anulowano aktualizację lub minął limit czasu");
                    MessageBox.Show(this,"Anulowano aktualizację lub minął limit czasu. Program pozostaje otwarty.","Karty Leczenia");
                }
                else UpdateFailed(ex);
            }
        }
        finally
        {
            installCancel=null;
            installingUpdate=false;
            if (!IsDisposed && !closingForUpdate) web.Enabled=true;
        }
    }
}
