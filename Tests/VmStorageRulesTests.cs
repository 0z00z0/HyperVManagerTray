using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>When a VM's files may be moved, and what a move may delete.</summary>
public sealed class VmStorageRulesTests : IDisposable
{
    private const long Gigabyte = 1L << 30;

    private readonly string _folder = Directory.CreateTempSubdirectory("hvt-files-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static VmFile Disk(string path, long? size = Gigabyte, VmFileKind kind = VmFileKind.Disk) => new(kind, path, path, size);

    private static VmFiles Vm(string? own, bool physical, params VmFile[] files) =>
        new("id", "Machine", "Off", physical, [], files, own);

    private static string? Refusal(VmFiles vm, string target = @"D:\New\Machine", bool hasFiles = false, long? free = 100 * Gigabyte) =>
        VmStorageRules.MoveRefusal(vm, target, hasFiles, free);

    [Fact]
    public void A_vm_whose_files_fit_is_moved() =>
        Assert.Null(Refusal(Vm(@"C:\Old\Machine", false, Disk(@"C:\Old\Machine\a.vhdx"), Disk(@"C:\Old\Machine\b.vhdx")), free: 2 * Gigabyte));

    [Fact]
    public void Two_disks_with_one_file_name_are_refused() =>
        Assert.Contains("Two disks", Refusal(Vm(null, false, Disk(@"C:\One\Disk.vhdx"), Disk(@"C:\Two\disk.VHDX"))));

    [Fact]
    public void A_physical_disk_is_refused() => Assert.Contains("physical disk", Refusal(Vm(null, true)));

    [Theory]
    [InlineData(@"C:\Old\Machine", true)]
    [InlineData(@"c:\old\machine\Sub\Machine", true)]
    [InlineData(@"C:\Old\Machine 2", false)]
    [InlineData(@"C:\Old", false)]
    public void A_target_in_the_current_folder_is_refused(string target, bool refused) =>
        Assert.Equal(refused, Refusal(Vm(@"C:\Old\Machine", false), target)?.Contains("inside") ?? false);

    [Theory]
    [InlineData(null, "Paused", false)]
    [InlineData(@"D:\New", "Paused", true)]
    [InlineData(@"D:\New", "Running", false)]
    public void Nothing_is_refused_until_a_folder_is_chosen(string? root, string state, bool refused) =>
        Assert.Equal(refused, VmStorageRules.ChoiceRefusal(root, "Machine", state) is not null);

    [Fact]
    public void A_target_with_files_is_refused() => Assert.Contains("already holds", Refusal(Vm(null, false), hasFiles: true));

    [Fact]
    public void Too_little_or_unknown_space_is_refused()
    {
        var vm = Vm(null, false, Disk(@"C:\a.vhdx"), Disk(@"C:\b.vhdx"), Disk(@"C:\parent.vhdx", 50 * Gigabyte, VmFileKind.ParentDisk));

        Assert.Null(Refusal(vm, free: 2 * Gigabyte));
        Assert.Contains("Not enough space", Refusal(vm, free: 2 * Gigabyte - 1));
        Assert.Contains("free space", Refusal(vm, free: null));
        Assert.Contains("a.vhdx", Refusal(Vm(null, false, Disk(@"C:\a.vhdx", null))));
    }

    [Theory]
    [InlineData(@"C:\VMs\Machine", @"C:\VMs\Machine")]
    [InlineData(@"D:\Default", null)]  // where Hyper-V keeps new VMs
    [InlineData(@"C:\", null)]
    [InlineData(@"C:\Shared", null)]   // another VM's disk lies there
    public void Only_a_folder_with_no_other_vm_is_the_vms_own(string configurationRoot, string? own) =>
        Assert.Equal(own, VmStorageRules.OwnFolder(configurationRoot, @"D:\Default", [@"C:\Shared\Other\disk.vhdx", @"C:\VMs\Machine 2"]));

    [Fact]
    public void Files_outside_the_vms_own_folder_are_marked()
    {
        var files = new[] { Disk(@"C:\VMs\Machine\a.vhdx"), Disk(@"C:\VMs\Machine 2\b.vhdx") };

        Assert.Equal([false, true], VmStorageRules.Rows(Vm(@"C:\VMs\Machine", false, files), 3).Select(r => r.Outside));
        Assert.Equal([true, true], VmStorageRules.Rows(Vm(null, false, files), 3).Select(r => r.Outside));
    }

    [Fact]
    public void What_hyper_v_reports_elsewhere_after_a_move_is_named()
    {
        var after = Vm(null, false, Disk(@"D:\New\Machine\a.vhdx"), Disk(@"C:\Old\b.avhdx"), Disk(@"C:\p.vhdx", kind: VmFileKind.ParentDisk))
            with { Roots = [@"D:\New\Machine", @"C:\Old"] };

        Assert.Equal([@"C:\Old\b.avhdx", @"C:\Old"], VmStorageRules.LeftBehind(after, @"D:\New\Machine"));
    }

    [Fact]
    public void Only_empty_folders_in_the_old_folder_are_deleted()
    {
        var old     = Directory.CreateDirectory(Path.Combine(_folder, "Machine")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(_folder, "Sibling")).FullName;
        Directory.CreateDirectory(Path.Combine(old, "Virtual Machines", "id"));
        var kept = Directory.CreateDirectory(Path.Combine(old, "Virtual Hard Disks", "Notes")).FullName;
        File.WriteAllText(Path.Combine(kept, "notes.txt"), "kept");

        EmptyFolders.DeleteIn(old);

        Assert.True(Directory.Exists(old));
        Assert.True(Directory.Exists(sibling));
        Assert.True(File.Exists(Path.Combine(kept, "notes.txt")));
        Assert.False(Directory.Exists(Path.Combine(old, "Virtual Machines")));
    }

    [Fact]
    public void A_link_in_the_old_folder_is_not_followed()
    {
        var old       = Directory.CreateDirectory(Path.Combine(_folder, "Machine")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "Elsewhere")).FullName;
        var empty     = Directory.CreateDirectory(Path.Combine(elsewhere, "Empty")).FullName;
        var link      = Path.Combine(old, "Link");
        // A junction, unlike a symbolic link, needs no administrator rights.
        using (var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{elsewhere}\"")
            { CreateNoWindow = true })!) made.WaitForExit();
        Assert.True(Directory.Exists(link));

        EmptyFolders.DeleteIn(old);

        Assert.True(Directory.Exists(empty));
        Directory.Delete(link);
    }
}
