using System.Runtime.CompilerServices;

namespace TapQueue.Client.Tests;

/// <summary>A test of the Linux client, or of something only Linux has (file modes, symbolic links without admin rights): skipped elsewhere.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute([CallerFilePath] string? file = null, [CallerLineNumber] int line = -1)
        : base(file, line)
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Only runs on Linux.";
    }
}

/// <summary><see cref="LinuxFactAttribute"/> for a theory.</summary>
public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute([CallerFilePath] string? file = null, [CallerLineNumber] int line = -1)
        : base(file, line)
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Only runs on Linux.";
    }
}
