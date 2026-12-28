using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tamarillo.Core;
using Tamarillo.Operations;

namespace Tamarillo.Engines
{
    /// <summary>
    /// Office documents through what the user already has: Microsoft Office (COM automation, invisible,
    /// read-only, never touching documents the user has open) or LibreOffice (headless, isolated profile so
    /// a running LibreOffice is not disturbed). Optional and detected.
    /// </summary>
    internal static class OfficeEngine
    {
        // Far beyond any real conversion; only there so a stuck one ends by itself.
        private static readonly TimeSpan OfficeTimeout = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan EndGrace = TimeSpan.FromSeconds(5);
        private static readonly SemaphoreSlim PowerPointTurn = new SemaphoreSlim(1);

        // Ignored by files without a password; one that has it is refused at once instead of asking in a hidden dialog.
        private const string NoPassword = "tamarillo";
        private const string MacrosNotDisabled = "O Office não permitiu abrir este arquivo com as macros desativadas.";

        public static bool CanConvert(Capabilities caps, FileKind kind, string targetExt) =>
            (caps.OfficeFor(kind) && OfficeFormat(kind, targetExt) != null) || (caps.LibreOffice != null && LibreFilter(targetExt) != null);

        public static Task ConvertAsync(Capabilities caps, string dataDirectory, FileItem input, string output, string targetExt, CancellationToken token)
        {
            if (caps.OfficeFor(input.Kind) && OfficeFormat(input.Kind, targetExt) != null)
            {
                return ConvertWithOfficeAsync(input, output, targetExt, id => Activator.CreateInstance(Type.GetTypeFromProgID(id, throwOnError: true)), OfficeTimeout, token);
            }
            if (caps.LibreOffice != null)
            {
                return ConvertWithLibreOfficeAsync(caps.LibreOffice, dataDirectory, input.Path, output, targetExt, token);
            }
            throw new OperationException("Instale o Microsoft Office ou o LibreOffice para converter este documento.");
        }

        /// <summary>Office SaveAs format code for a target, or null.</summary>
        private static int? OfficeFormat(FileKind kind, string ext)
        {
            switch (kind)
            {
                case FileKind.Document:
                case FileKind.Text:
                case FileKind.Pdf:
                    switch (ext)
                    {
                        case "pdf": return 17;   // wdExportFormatPDF (ExportAsFixedFormat)
                        case "docx": return 16;  // wdFormatXMLDocument
                        case "rtf": return 6;    // wdFormatRTF
                        case "txt": return 2;    // wdFormatText (+ UTF-8 encoding)
                        case "html": return 10;  // wdFormatFilteredHTML
                        case "odt": return 23;   // wdFormatOpenDocumentText
                    }
                    break;
                case FileKind.Spreadsheet:
                case FileKind.Data:
                    switch (ext)
                    {
                        case "pdf": return 0;    // xlTypePDF (ExportAsFixedFormat)
                        case "xlsx": return 51;  // xlOpenXMLWorkbook
                        case "csv": return 62;   // xlCSVUTF8
                        case "ods": return 60;   // xlOpenDocumentSpreadsheet
                    }
                    break;
                case FileKind.Presentation:
                    switch (ext)
                    {
                        case "pdf": return 32;   // ppSaveAsPDF
                        case "pptx": return 24;  // ppSaveAsOpenXMLPresentation
                        case "odp": return 35;   // ppSaveAsOpenDocumentPresentation
                    }
                    break;
            }
            return null;
        }

        private static string LibreFilter(string ext)
        {
            switch (ext)
            {
                case "pdf": return "pdf";
                case "docx": return "docx:\"MS Word 2007 XML\"";
                case "odt": return "odt";
                case "rtf": return "rtf";
                case "txt": return "txt:Text (encoded):UTF8";
                case "html": return "html";
                case "xlsx": return "xlsx:\"Calc MS Excel 2007 XML\"";
                case "ods": return "ods";
                case "csv": return "csv:\"Text - txt - csv (StarCalc)\":44,34,76";
                case "pptx": return "pptx:\"Impress MS PowerPoint 2007 XML\"";
                case "odp": return "odp";
                default: return null;
            }
        }

        /// <summary>
        /// Converts through the installed Office on its own thread, and always returns: when cancelled or past
        /// <paramref name="timeout"/> (a hidden dialog nobody can answer) it ends the Office process the conversion
        /// started. A busy instance of the user's is left alone; what it still writes is discarded.
        /// </summary>
        internal static async Task ConvertWithOfficeAsync(FileItem input, string output, string ext, Func<string, object> create, TimeSpan timeout, CancellationToken token)
        {
            // Every PowerPoint conversion shares one PowerPoint process: taking turns, none closes it under another.
            bool shared = input.Kind == FileKind.Presentation;
            if (shared)
            {
                await PowerPointTurn.WaitAsync(token).ConfigureAwait(false);
            }
            try
            {
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (stop.Token.Register(() => stopped.TrySetResult(true)))
                    {
                        stop.CancelAfter(timeout);
                        CancellationToken stopToken = stop.Token;
                        var process = new OfficeProcess(ProcessFor(input.Kind));
                        Task work = StaWorker.Run(() => ConvertWithOffice(input, output, ext, create, process, stopToken), "Tamarillo.Office");
                        await Task.WhenAny(work, stopped.Task).ConfigureAwait(false);
                        if (!stop.IsCancellationRequested || work.Status == TaskStatus.RanToCompletion)
                        {
                            await work.ConfigureAwait(false);
                            return;
                        }
                        if (!work.IsCompleted)
                        {
                            process.End();
                            await Task.WhenAny(work, Task.Delay(EndGrace)).ConfigureAwait(false);
                        }
                        _ = work.ContinueWith(t =>
                        {
                            _ = t.Exception;
                            OutputPaths.Discard(output);
                        }, TaskScheduler.Default);
                    }
                }
                token.ThrowIfCancellationRequested();
                throw new OperationException("O Office demorou demais para responder e a conversão foi interrompida.");
            }
            finally
            {
                if (shared)
                {
                    PowerPointTurn.Release();
                }
            }
        }

        private static string ProgIdFor(FileKind kind) =>
            kind == FileKind.Spreadsheet || kind == FileKind.Data ? "Excel.Application"
            : kind == FileKind.Presentation ? "PowerPoint.Application"
            : "Word.Application";

        private static string ProcessFor(FileKind kind) =>
            kind == FileKind.Spreadsheet || kind == FileKind.Data ? "EXCEL"
            : kind == FileKind.Presentation ? "POWERPNT"
            : "WINWORD";

        private static void ConvertWithOffice(FileItem input, string output, string ext, Func<string, object> create, OfficeProcess process, CancellationToken stop)
        {
            if (input.Kind == FileKind.Presentation && IsProtectedPresentation(input.Path))
            {
                // PowerPoint's Open takes no password, so it would ask for one.
                throw new OperationException("Esta apresentação está protegida por senha.");
            }
            int format = OfficeFormat(input.Kind, ext).Value;
            dynamic app = null;
            dynamic document = null;
            bool quit = false;
            bool closed = false;
            // Settings to put back when the instance stays open because it is the user's.
            var restore = new List<Action>();
            try
            {
                app = process.Start(() => create(ProgIdFor(input.Kind)));
                quit = !process.IsUsers;
                stop.ThrowIfCancellationRequested();
                quit = quit && OpenDocuments(app, input.Kind) == 0;
                DisableMacros(app, restore);
                switch (input.Kind)
                {
                    case FileKind.Spreadsheet:
                    case FileKind.Data:
                        bool alerts = app.DisplayAlerts, updating = app.ScreenUpdating;
                        restore.Add(() => app.DisplayAlerts = alerts);
                        restore.Add(() => app.ScreenUpdating = updating);
                        app.DisplayAlerts = false;
                        app.ScreenUpdating = false;
                        document = app.Workbooks.Open(input.Path, UpdateLinks: 0, ReadOnly: true, Password: NoPassword, AddToMru: false);
                        stop.ThrowIfCancellationRequested();
                        if (ext == "pdf")
                        {
                            document.ExportAsFixedFormat(0, output);
                        }
                        else
                        {
                            document.SaveAs(output, format);
                        }
                        document.Close(false);
                        break;
                    case FileKind.Presentation:
                        document = app.Presentations.Open(input.Path, -1 /* ReadOnly */, 0 /* Untitled */, 0 /* WithWindow */);
                        stop.ThrowIfCancellationRequested();
                        document.SaveAs(output, format);
                        document.Close();
                        break;
                    default:
                        bool visible = app.Visible;
                        int wordAlerts = (int)app.DisplayAlerts;
                        restore.Add(() => app.Visible = visible);
                        restore.Add(() => app.DisplayAlerts = wordAlerts);
                        app.Visible = false;
                        app.DisplayAlerts = 0;
                        document = app.Documents.Open(input.Path, ConfirmConversions: false, ReadOnly: true, AddToRecentFiles: false, PasswordDocument: NoPassword, Visible: false);
                        stop.ThrowIfCancellationRequested();
                        if (ext == "pdf")
                        {
                            document.ExportAsFixedFormat(output, 17);
                        }
                        else if (ext == "txt")
                        {
                            document.SaveAs2(output, format, Encoding: 65001);
                        }
                        else
                        {
                            document.SaveAs2(output, format);
                        }
                        document.Close(0);
                        break;
                }
                closed = true;
            }
            catch (COMException ex)
            {
                throw new OperationException("O Office não conseguiu converter este arquivo.", ex);
            }
            finally
            {
                if (document != null)
                {
                    if (!closed)
                    {
                        CloseUnsaved(document, input.Kind);
                    }
                    Release(document);
                }
                if (app != null)
                {
                    Leave(app, input.Kind, quit, restore);
                    Release(app);
                }
            }
        }

        /// <summary>Macros of the opened file never run. Without that certainty the file is not opened.</summary>
        private static void DisableMacros(dynamic app, List<Action> restore)
        {
            const int forceDisable = 3; // msoAutomationSecurityForceDisable
            try
            {
                int previous = (int)app.AutomationSecurity;
                restore.Add(() => app.AutomationSecurity = previous);
                app.AutomationSecurity = forceDisable;
                if ((int)app.AutomationSecurity == forceDisable)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                throw new OperationException(MacrosNotDisabled, ex);
            }
            throw new OperationException(MacrosNotDisabled);
        }

        /// <summary>Quits an instance that was started for the conversion and still has nothing open; any other gets its settings back.</summary>
        private static void Leave(dynamic app, FileKind kind, bool quit, List<Action> restore)
        {
            try
            {
                // Counted again: the user may have opened a document in it meanwhile.
                if (quit && OpenDocuments(app, kind) == 0)
                {
                    app.Quit();
                    return;
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Log?.Warn("Office did not quit: " + ex.Message);
            }
            foreach (Action undo in restore)
            {
                try
                {
                    undo();
                }
                catch (Exception ex)
                {
                    Diagnostics.Log?.Warn("Office setting not restored: " + ex.Message);
                }
            }
        }

        private static int OpenDocuments(dynamic app, FileKind kind) =>
            (int)(kind == FileKind.Spreadsheet || kind == FileKind.Data ? app.Workbooks.Count
                : kind == FileKind.Presentation ? app.Presentations.Count
                : app.Documents.Count);

        private static void CloseUnsaved(dynamic document, FileKind kind)
        {
            try
            {
                if (kind == FileKind.Presentation)
                {
                    document.Close();
                }
                else if (kind == FileKind.Spreadsheet || kind == FileKind.Data)
                {
                    document.Close(false);
                }
                else
                {
                    document.Close(0);
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Log?.Warn("Office document not closed: " + ex.Message);
            }
        }

        private static void Release(object o)
        {
            if (Marshal.IsComObject(o))
            {
                Marshal.FinalReleaseComObject(o);
            }
        }

        /// <summary>
        /// True for a PowerPoint file that needs a password to open. A protected PPTX is not a ZIP but a compound file
        /// with an "EncryptedPackage" stream; a protected PPT says so in its CurrentUserAtom ([MS-PPT] 2.3.2).
        /// </summary>
        internal static bool IsProtectedPresentation(string path)
        {
            byte[] encryptedPackage = Encoding.Unicode.GetBytes("EncryptedPackage");
            byte[] encryptedToken = { 0x14, 0, 0, 0, 0xDF, 0xC4, 0xD1, 0xF3 };
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var buffer = new byte[1 << 20];
                int kept = 0, read;
                bool first = true;
                while ((read = stream.Read(buffer, kept, buffer.Length - kept)) > 0)
                {
                    int length = kept + read;
                    if (first && (length < 8 || BitConverter.ToUInt64(buffer, 0) != 0xE11AB1A1E011CFD0))
                    {
                        return false; // not a compound file
                    }
                    first = false;
                    for (int i = 0; i < length; i++)
                    {
                        if ((buffer[i] == encryptedPackage[0] && Matches(buffer, i, length, encryptedPackage))
                            || (buffer[i] == encryptedToken[0] && Matches(buffer, i, length, encryptedToken)))
                        {
                            return true;
                        }
                    }
                    kept = Math.Min(encryptedPackage.Length - 1, length);
                    Buffer.BlockCopy(buffer, length - kept, buffer, 0, kept);
                }
                return false;
            }
        }

        private static bool Matches(byte[] data, int offset, int length, byte[] pattern)
        {
            if (offset + pattern.Length > length)
            {
                return false;
            }
            for (int i = 0; i < pattern.Length; i++)
            {
                if (data[offset + i] != pattern[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static async Task ConvertWithLibreOfficeAsync(string soffice, string dataDirectory, string input, string output, string ext, CancellationToken token)
        {
            string outDir = Path.Combine(Path.GetDirectoryName(output), "~tamarillo-lo-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(outDir);
            try
            {
                string profile = new Uri(Path.Combine(dataDirectory, "libreoffice-profile")).AbsoluteUri;
                string args = $"-env:UserInstallation={profile} --headless --norestore --nologo --convert-to {LibreFilter(ext)} --outdir \"{outDir}\" \"{input}\"";
                var info = new ProcessStartInfo(soffice, args) { UseShellExecute = false, CreateNoWindow = true };
                using (Process process = Process.Start(info))
                using (ProcessTree.Of(process)) // leaving, cancelled or not, also ends the soffice.bin it started
                {
                    try
                    {
                        process.PriorityClass = ProcessPriorityClass.BelowNormal;
                    }
                    catch
                    {
                    }
                    while (!process.WaitForExit(100))
                    {
                        await Task.Delay(150, token).ConfigureAwait(false);
                    }
                }
                string produced = Directory.EnumerateFiles(outDir).FirstOrDefault();
                if (produced == null)
                {
                    throw new OperationException("O LibreOffice não conseguiu converter este arquivo.");
                }
                File.Move(produced, output);
            }
            finally
            {
                OutputPaths.Discard(outDir);
            }
        }
    }
}
