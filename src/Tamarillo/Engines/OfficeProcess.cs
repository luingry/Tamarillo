using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Tamarillo.Core;
using Tamarillo.Native;

namespace Tamarillo.Engines
{
    /// <summary>
    /// Tells the Office process a conversion started from the ones the user has, so a conversion that hangs can be
    /// ended without ever touching the user's. When in doubt, nothing is ended.
    /// </summary>
    internal sealed class OfficeProcess
    {
        private static readonly object Starting = new object();

        // Ids started by conversions: PowerPoint may still be closing when the next file asks for it again.
        private static readonly HashSet<int> Ours = new HashSet<int>();

        // Main windows of Word, Excel and PowerPoint: visible only when the user is working in that process.
        private static readonly string[] MainWindows = { "OpusApp", "XLMAIN", "PPTFrameClass" };

        private readonly string _name;
        private volatile HashSet<int> _before;
        private int _id;

        /// <param name="name">Executable name without extension.</param>
        public OfficeProcess(string name) => _name = name;

        /// <summary>The application object belongs to a process that was already running, the user's.</summary>
        public bool IsUsers { get; private set; }

        /// <summary>Creates the application object and finds out which process serves it. One at a time, so two conversions never mix theirs up.</summary>
        public object Start(Func<object> create)
        {
            lock (Starting)
            {
                HashSet<int> before = Running();
                _before = before;
                object app = create();
                HashSet<int> after = Running();
                lock (Ours)
                {
                    _id = Find(before, after, Ours);
                    if (before.Contains(_id) && HasVisibleMainWindow(_id))
                    {
                        _id = 0; // the user took it over since
                    }
                    IsUsers = _id == 0 && before.Count > 0 && after.IsSubsetOf(before);
                    if (_id != 0)
                    {
                        Ours.Add(_id);
                    }
                }
                return app;
            }
        }

        /// <summary>The one process that appeared, or the one left from an earlier conversion; 0 when it is not certain.</summary>
        internal static int Find(ICollection<int> before, ICollection<int> after, ICollection<int> ours)
        {
            int[] started = after.Except(before).ToArray();
            if (started.Length > 0)
            {
                return started.Length == 1 ? started[0] : 0;
            }
            return after.Count == 1 && ours.Contains(after.First()) ? after.First() : 0;
        }

        /// <summary>
        /// Ends the process this conversion started. Only one that Windows launched for automation (COM adds
        /// "-Embedding" to its command line) and whose main window the user cannot see. False if nothing was ended.
        /// </summary>
        public bool End()
        {
            int id = _id;
            if (id == 0 && _before != null)
            {
                id = Find(_before, Running(), Array.Empty<int>()); // still starting
            }
            if (id == 0)
            {
                return false;
            }
            try
            {
                using (Process process = Process.GetProcessById(id))
                {
                    IntPtr handle = process.Handle; // held: the id cannot be given to another process meanwhile
                    if (!string.Equals(process.ProcessName, _name, StringComparison.OrdinalIgnoreCase)
                        || CommandLine(handle).IndexOf("-Embedding", StringComparison.OrdinalIgnoreCase) < 0
                        || HasVisibleMainWindow(id))
                    {
                        return false;
                    }
                    process.Kill();
                    process.WaitForExit(3000);
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception)
            {
                Diagnostics.Log?.Warn("Office process not ended: " + ex.Message);
                return false;
            }
        }

        private HashSet<int> Running()
        {
            int session;
            using (Process current = Process.GetCurrentProcess())
            {
                session = current.SessionId;
            }
            var ids = new HashSet<int>();
            foreach (Process process in Process.GetProcessesByName(_name))
            {
                using (process)
                {
                    if (process.SessionId == session)
                    {
                        ids.Add(process.Id);
                    }
                }
            }
            return ids;
        }

        private static bool HasVisibleMainWindow(int id)
        {
            foreach (string name in MainWindows)
            {
                IntPtr window = IntPtr.Zero;
                while ((window = NativeMethods.FindWindowEx(IntPtr.Zero, window, name, null)) != IntPtr.Zero)
                {
                    NativeMethods.GetWindowThreadProcessId(window, out int owner);
                    if (owner == id && NativeMethods.IsWindowVisible(window))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>The command line of a process, or an empty text when Windows does not tell.</summary>
        internal static string CommandLine(IntPtr process)
        {
            const int processCommandLineInformation = 60;
            NtQueryInformationProcess(process, processCommandLineInformation, IntPtr.Zero, 0, out int length);
            if (length <= 0)
            {
                return string.Empty;
            }
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (NtQueryInformationProcess(process, processCommandLineInformation, buffer, length, out _) != 0)
                {
                    return string.Empty;
                }
                // UNICODE_STRING: length in bytes, then (pointer-aligned) the text's address, inside the same buffer.
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2) ?? string.Empty;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int length, out int returned);
    }
}
