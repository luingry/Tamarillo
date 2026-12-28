using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Tamarillo.Core;

namespace Tamarillo.Engines
{
    /// <summary>
    /// A helper process and everything it starts, held in one Windows job object: ending the tree ends them all
    /// (soffice.exe hands its work to soffice.bin), and so does the end of the host itself.
    /// </summary>
    internal sealed class ProcessTree : IDisposable
    {
        private const int BasicAccountingInformation = 1;
        private const int ExtendedLimitInformation = 9;
        private const uint KillOnJobClose = 0x2000;

        private readonly Process _process;
        private readonly SafeFileHandle _job;

        private ProcessTree(Process process, SafeFileHandle job)
        {
            _process = process;
            _job = job;
        }

        /// <summary>Takes charge of a process that was just started.</summary>
        public static ProcessTree Of(Process process)
        {
            SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
            try
            {
                var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
                if (job.IsInvalid
                    || !SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf(typeof(ExtendedLimits)))
                    || !AssignProcessToJobObject(job, process.Handle))
                {
                    throw new Win32Exception();
                }
                return new ProcessTree(process, job);
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
            {
                job.Dispose();
                if (!HasExited(process))
                {
                    Diagnostics.Log?.Warn("Process without a job object: " + ex.Message);
                }
                return new ProcessTree(process, null);
            }
        }

        /// <summary>Ends every process of the tree without waiting for it (safe on the UI thread).</summary>
        public void End()
        {
            if (_job != null)
            {
                TerminateJobObject(_job, 1);
                return;
            }
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
            {
            }
        }

        /// <summary>Ends whatever is still running and waits a moment for it, so its files can be cleaned up.</summary>
        public void Dispose()
        {
            End();
            if (_job == null)
            {
                return;
            }
            for (int tries = 0; tries < 150 && Running() > 0; tries++)
            {
                Thread.Sleep(20);
            }
            _job.Dispose();
        }

        private uint Running() =>
            QueryInformationJobObject(_job, BasicAccountingInformation, out Accounting accounting, Marshal.SizeOf(typeof(Accounting)), IntPtr.Zero)
                ? accounting.ActiveProcesses
                : 0;

        private static bool HasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Accounting
        {
            public long TotalUserTime;
            public long TotalKernelTime;
            public long ThisPeriodTotalUserTime;
            public long ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount;
            public uint TotalProcesses;
            public uint ActiveProcesses;
            public uint TotalTerminatedProcesses;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out Accounting info, int length, IntPtr returned);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    }
}
