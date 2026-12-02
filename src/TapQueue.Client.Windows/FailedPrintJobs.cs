using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TapQueue.Client.Windows;

/// <summary>
/// Takes a job the TapQueue server refused (too many pages for its queue, too much waiting) out of
/// this person's own Windows print queue. Windows keeps a refused job there marked Error, where it
/// sits until someone deletes it, and the tray has already said why it didn't print.
/// </summary>
internal static class FailedPrintJobs
{
    private const int JobStatusError = 0x2;
    private const int JobControlDelete = 5;

    /// <summary>
    /// Deletes this Windows user's jobs on <paramref name="printer"/> named <paramref name="document"/>
    /// that are marked Error and were sent in the last <paramref name="within"/>: the refused one, not
    /// an older job that happens to have the same name. Returns how many; anything that can't be read
    /// or deleted is left as it is.
    /// </summary>
    public static int Remove(string printer, string document, TimeSpan within)
    {
        if (!OpenPrinter(printer, out var handle, IntPtr.Zero))
            return 0;
        try
        {
            var since = DateTime.UtcNow - within;
            var removed = 0;
            foreach (var job in Jobs(handle))
            {
                if ((job.Status & JobStatusError) == 0
                    || !string.Equals(job.Document, document, StringComparison.Ordinal)
                    || !string.Equals(job.UserName, Environment.UserName, StringComparison.OrdinalIgnoreCase)
                    || job.Submitted.ToUtc() < since)
                    continue;
                if (SetJob(handle, job.JobId, 0, IntPtr.Zero, JobControlDelete))
                    removed++;
            }
            return removed;
        }
        catch (Win32Exception)
        {
            return 0;
        }
        finally
        {
            ClosePrinter(handle);
        }
    }

    private static List<JobInfo1> Jobs(IntPtr printer)
    {
        EnumJobs(printer, 0, 255, 1, IntPtr.Zero, 0, out var needed, out _);
        if (needed == 0)
            return [];
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!EnumJobs(printer, 0, 255, 1, buffer, needed, out _, out var count))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var size = Marshal.SizeOf<JobInfo1>();
            return Enumerable.Range(0, count).Select(i => Marshal.PtrToStructure<JobInfo1>(buffer + i * size)).ToList();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JobInfo1
    {
        public int JobId;
        public string PrinterName;
        public string MachineName;
        public string UserName;
        public string Document;
        public string Datatype;
        public string StatusText;
        public int Status;
        public int Priority;
        public int Position;
        public int TotalPages;
        public int PagesPrinted;
        public SystemTime Submitted;
    }

    /// <summary>When a job was sent, in UTC (as EnumJobs gives it).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public short Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;

        public readonly DateTime ToUtc() => Year < 1601 ? DateTime.MinValue
            : new DateTime(Year, Month, Day, Hour, Minute, Second, Milliseconds, DateTimeKind.Utc);
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenPrinterW")]
    private static extern bool OpenPrinter(string name, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "EnumJobsW")]
    private static extern bool EnumJobs(IntPtr printer, int firstJob, int count, int level, IntPtr jobs, int size, out int needed, out int returned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetJobW")]
    private static extern bool SetJob(IntPtr printer, int jobId, int level, IntPtr job, int command);
}
