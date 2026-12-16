using GraphicsFileWatchdog.Core;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Xunit;

namespace GraphicsFileWatchdog.Tests;

public sealed class ExclusiveFileProbeTests
{
    [Fact]
    public void Existing_file_is_readable_exclusively_without_changing_contents_or_length()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "source.bin");
        byte[] expected = [0, 1, 2, 127, 255];
        File.WriteAllBytes(path, expected);

        Assert.Equal(ExclusiveProbeResult.Available, new ExclusiveFileProbe().Probe(path));

        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Equal(expected.Length, new FileInfo(path).Length);
    }

    [Fact]
    public void Missing_file_and_parent_are_missing_and_are_not_created()
    {
        using var directory = new TemporaryDirectory();
        var missingParent = Path.Combine(directory.Path, "absent", "source.bin");
        var missingFile = Path.Combine(directory.Path, "source.bin");
        var probe = new ExclusiveFileProbe();

        Assert.Equal(ExclusiveProbeResult.Missing, probe.Probe(missingFile));
        Assert.Equal(ExclusiveProbeResult.Missing, probe.Probe(missingParent));
        Assert.False(File.Exists(missingFile));
        Assert.False(Directory.Exists(Path.GetDirectoryName(missingParent)));
    }

    [Fact]
    public void Read_only_source_can_be_probed_without_write_access()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "readonly.bin");
        File.WriteAllBytes(path, [4, 5, 6]);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            Assert.Equal(ExclusiveProbeResult.Available, new ExclusiveFileProbe().Probe(path));
            Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Another_nonsharing_handle_classifies_as_sharing_violation()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "locked.bin");
        File.WriteAllBytes(path, [1]);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal(ExclusiveProbeResult.SharingViolation, new ExclusiveFileProbe().Probe(path));
    }

    [Fact]
    public void File_removed_after_precheck_is_reported_as_missing_without_recreation()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "vanishing.bin");
        File.WriteAllBytes(path, [8]);
        Assert.True(File.Exists(path)); // Simulate a caller's racy preliminary check.
        File.Delete(path);

        Assert.Equal(ExclusiveProbeResult.Missing, new ExclusiveFileProbe().Probe(path));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void File_or_parent_removed_at_probe_seam_is_missing_and_never_recreated(bool removeParent)
    {
        using var directory = new TemporaryDirectory();
        var parent = Path.Combine(directory.Path, "parent");
        Directory.CreateDirectory(parent);
        var path = Path.Combine(parent, "vanishing.bin");
        File.WriteAllBytes(path, [9, 8, 7]);
        var precheckPassed = false;
        var probe = new ExclusiveFileProbe(candidate =>
        {
            Assert.Equal(path, candidate);
            Assert.True(File.Exists(candidate));
            precheckPassed = true;
            if (removeParent) Directory.Delete(parent, recursive: true);
            else File.Delete(candidate);
        });

        Assert.Equal(ExclusiveProbeResult.Missing, probe.Probe(path));
        Assert.True(precheckPassed);
        Assert.False(File.Exists(path));
        Assert.Equal(removeParent, !Directory.Exists(parent));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Read_only_acl_allows_real_exclusive_read_without_changing_content()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "acl-read.bin");
        byte[] expected = [10, 20, 30, 40];
        File.WriteAllBytes(path, expected);
        var original = GetDacl(path);
        try
        {
            SetDacl(path, CurrentUserDacl("GR"));
            Assert.Equal(ExclusiveProbeResult.Available, new ExclusiveFileProbe().Probe(path));
            Assert.Equal(expected, File.ReadAllBytes(path));
            Assert.Equal(expected.Length, new FileInfo(path).Length);
        }
        finally { SetDacl(path, original); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Acl_denied_read_is_access_denied_not_a_sharing_violation()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "acl-denied.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        var original = GetDacl(path);
        try
        {
            SetDacl(path, CurrentUserDacl(""));
            Assert.Equal(ExclusiveProbeResult.AccessDenied, new ExclusiveFileProbe().Probe(path));
            Assert.True(File.Exists(path));
        }
        finally { SetDacl(path, original); }
    }

    [Fact]
    public void Existing_handle_with_incompatible_share_mode_is_real_sharing_violation()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "share.bin");
        File.WriteAllBytes(path, [5]);
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal(ExclusiveProbeResult.SharingViolation, new ExclusiveFileProbe().Probe(path));
    }

    [SupportedOSPlatform("windows")]
    private static string CurrentUserDacl(string rights)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("Current Windows SID is unavailable.");
        return $"D:P(A;;{rights};;;{sid})";
    }

    [SupportedOSPlatform("windows")]
    private static string GetDacl(string path)
    {
        if (!GetFileSecurity(path, 4, IntPtr.Zero, 0, out var required) && Marshal.GetLastWin32Error() != 122)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var descriptor = Marshal.AllocHGlobal(checked((int)required));
        try
        {
            if (!GetFileSecurity(path, 4, descriptor, required, out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (!GetSecurityDescriptorDacl(descriptor, out var present, out var dacl, out _ ) || !present)
                throw new InvalidOperationException("File has no readable DACL.");
            if (!ConvertSecurityDescriptorToStringSecurityDescriptor(descriptor, 1, 4, out var sddl, out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try { return Marshal.PtrToStringUni(sddl)!; }
            finally { LocalFree(sddl); }
        }
        finally { Marshal.FreeHGlobal(descriptor); }
    }

    [SupportedOSPlatform("windows")]
    private static void SetDacl(string path, string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!SetFileSecurity(path, 4, descriptor))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { LocalFree(descriptor); }
    }

    [DllImport("advapi32.dll", EntryPoint = "GetFileSecurityW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetFileSecurity(string path, uint information, IntPtr descriptor, uint length, out uint needed);
    [DllImport("advapi32.dll", EntryPoint = "SetFileSecurityW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetFileSecurity(string path, uint information, IntPtr dacl);
    [DllImport("advapi32.dll", EntryPoint = "GetSecurityDescriptorDacl", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(IntPtr descriptor, out bool present, out IntPtr dacl, out bool defaulted);
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("advapi32.dll", EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr descriptor, uint revision, uint information, out IntPtr sddl, out uint length);
    [DllImport("kernel32.dll", EntryPoint = "LocalFree")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }
        public string Path { get; } = null!;

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
