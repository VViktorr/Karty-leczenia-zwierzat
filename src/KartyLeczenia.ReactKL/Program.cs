using System.Globalization;
using KartyLeczenia;

namespace KartyLeczenia.ReactKL;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, args) => CrashLog.Write("ReactKL.UI", args.Exception);
        CrashLog.Initialize();
        bool elevated=ClientUpdates.Elevated();
        ClientUpdates.Log($"Start {ReactUpdateService.CurrentVersion}, administrator={elevated}");
        if (args.Contains("--after-install") && elevated)
        {
            CrashLog.Write("ReactKL.Update Elevated restart blocked");
            MessageBox.Show("Instalacja zakończona. Otwórz Karty Leczenia ze zwykłego skrótu w menu Start, aby program działał bez uprawnień administratora.",
                "Karty Leczenia", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try { Application.Run(new ReactWindow()); }
        catch (Exception error)
        {
            CrashLog.Write("ReactKL.Fatal", error);
            MessageBox.Show("Nie udało się uruchomić ReactKL:\n" + error.Message,
                "ReactKL", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
