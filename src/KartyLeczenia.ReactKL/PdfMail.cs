using System.Runtime.InteropServices;

namespace KartyLeczenia.ReactKL;

internal static class PdfMail
{
    // MAPI is synchronous and may block until the user closes the mail composer.
    // Run it on its own STA thread and keep a separate attachment file independent
    // of the print preview's temporary PDF.
    internal static Task ComposeInBackground(string sourcePdf, string fileName, string? address, bool statement = false)
    {
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KartyLeczenia", "MailAttachments");
        Directory.CreateDirectory(directory);
        string attachment = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pdf");
        File.Copy(sourcePdf, attachment);

        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                // Old attachments are retained while external mail clients may need them.
                // Remove files older than 30 days, never the current attachment.
                foreach (var old in Directory.EnumerateFiles(directory, "*.pdf"))
                {
                    if (string.Equals(old, attachment, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-30))
                            File.Delete(old);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                Compose(0, attachment, fileName, address, statement);
                result.TrySetResult();
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "KartyLeczenia-MAPI"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }

    const uint MapiLogonUi = 0x00000001;
    const uint MapiDialog = 0x00000008;
    const uint MapiUserAbort = 1;

    internal static void Compose(nint owner, string path, string fileName, string? address, bool statement = false)
    {
        var file = new MapiFile
        {
            Position = uint.MaxValue,
            Path = path,
            FileName = fileName
        };
        nint attachment = Marshal.AllocHGlobal(Marshal.SizeOf<MapiFile>());
        bool initialized = false;
        nint recipient = 0;
        bool recipientInitialized = false;
        try
        {
            Marshal.StructureToPtr(file, attachment, false);
            initialized = true;
            if (!string.IsNullOrWhiteSpace(address))
            {
                recipient = Marshal.AllocHGlobal(Marshal.SizeOf<MapiRecipient>());
                Marshal.StructureToPtr(new MapiRecipient
                {
                    Class = 1,
                    Name = address,
                    Address = "SMTP:" + address
                }, recipient, false);
                recipientInitialized = true;
            }

            var message = new MapiMessage
            {
                Subject = statement ? "Informacja o stanie rozrachunków" : "Karta leczenia zwierząt",
                Body = statement ? "Dzień dobry,\r\n\r\nw załączeniu przesyłamy informacyjne zestawienie nierozliczonych faktur. Ostatnie wpłaty mogą jeszcze nie być widoczne w zestawieniu.\r\n\r\nZ poważaniem" : "Dzień dobry,\r\n\r\nw załączeniu karta leczenia zwierząt.",
                RecipientCount = recipientInitialized ? 1u : 0u,
                Recipients = recipient,
                FileCount = 1,
                Files = attachment
            };
            uint result = SendMail(0, owner, ref message, MapiLogonUi | MapiDialog, 0);
            if (result is not (0 or MapiUserAbort))
                throw new InvalidOperationException(
                    $"Nie udało się otworzyć wiadomości z załącznikiem (kod MAPI {result}). Zapisz PDF i dołącz go w swojej poczcie.");
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            throw new InvalidOperationException(
                "Program pocztowy nie udostępnia obsługi MAPI. Zapisz PDF i dołącz go w swojej poczcie.", ex);
        }
        finally
        {
            if (recipientInitialized) Marshal.DestroyStructure<MapiRecipient>(recipient);
            if (recipient != 0) Marshal.FreeHGlobal(recipient);
            if (initialized) Marshal.DestroyStructure<MapiFile>(attachment);
            Marshal.FreeHGlobal(attachment);
        }
    }

    [DllImport("mapi32.dll", EntryPoint = "MAPISendMailW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint SendMail(nint session, nint owner, ref MapiMessage message, uint flags, uint reserved);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MapiMessage
    {
        public uint Reserved;
        public string? Subject;
        public string? Body;
        public string? MessageType;
        public string? DateReceived;
        public string? ConversationId;
        public uint Flags;
        public nint Originator;
        public uint RecipientCount;
        public nint Recipients;
        public uint FileCount;
        public nint Files;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MapiRecipient
    {
        public uint Reserved;
        public uint Class;
        public string Name;
        public string Address;
        public uint EntryIdSize;
        public nint EntryId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MapiFile
    {
        public uint Reserved;
        public uint Flags;
        public uint Position;
        public string Path;
        public string FileName;
        public nint FileType;
    }
}
