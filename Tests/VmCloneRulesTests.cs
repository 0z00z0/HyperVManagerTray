using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>What a clone with empty disks copies, leaves out and refuses.</summary>
public sealed class VmCloneRulesTests
{
    private const long Gigabyte = 1L << 30, Megabyte = 1L << 20;

    private static DiskDetails Details(string path, int type = DiskDetails.Dynamic, long capacity = 127 * Gigabyte, long block = 32 * Megabyte,
        int sector = 512, string? parent = null) =>
        new(path, DiskDetails.Vhdx, type, parent, capacity) { BlockSize = block, LogicalSector = sector, PhysicalSector = 4096 };

    private static CloneDisk Disk(string path, string place = "A\\0\\0\\L", DiskDetails? details = null, bool shared = false, bool memory = false) =>
        new(place, path, [(path, details ?? Details(path))], shared, memory);

    private static CloneSource Vm(params CloneDisk[] disks) => new("id", "Machine", "Off",
        new VmSummary("id", "Off", 4, 4 * Gigabyte, true, 2 * Gigabyte, 8 * Gigabyte, disks.Length, null, 0, 2, ["Lab"], null),
        disks, false, false, false, false, false, 0, 0);

    // ── Refusals ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Off", null)]
    [InlineData("Running", "Shut it down first")]
    [InlineData("Saved", "saved and cannot be cloned")]
    [InlineData("Unknown", "could not be read")]
    public void Only_a_vm_that_is_off_is_cloned(string state, string? part) => Refused(Vm(Disk(@"C:\a.vhdx")) with { State = state }, part);

    [Fact]
    public void What_cannot_be_copied_safely_is_refused()
    {
        var vm = Vm(Disk(@"C:\a.vhdx"));
        Refused(vm with { HasPhysicalDisk = true }, "physical disk");
        Refused(vm with { Shielded = true }, "shielded");
        Refused(vm with { GuestStateIsolated = true }, "guest state isolation");
        Refused(Vm(Disk(@"C:\a.vhdx"), Disk(@"C:\b.vhdx", shared: true)), "b.vhdx is shared");
        Refused(Vm(Disk(@"C:\a.vhdx"), Disk(@"C:\b.vhdpmem", memory: true)), "persistent memory");
    }

    [Fact]
    public void Devices_that_are_left_out_are_no_reason_to_refuse() =>
        Refused(Vm(Disk(@"C:\a.vhdx")) with { AssignedDevices = 1, FibreChannelAdapters = 1, HasVirtualTpm = true }, null);

    [Fact]
    public void A_disk_whose_first_file_cannot_be_read_is_refused_by_that_file()
    {
        var child = Details(@"C:\child.vhdx", DiskDetails.Differencing, parent: @"C:\base.vhdx");
        Refused(Vm(new CloneDisk("p", @"C:\child.vhdx", [(@"C:\child.vhdx", child), (@"C:\base.vhdx", null)], false, false)), "base.vhdx could not be read");
        Refused(Vm(new CloneDisk("p", @"C:\child.vhdx", [(@"C:\child.vhdx", child)], false, false)), "child.vhdx could not be read");
        Refused(Vm(new CloneDisk("p", @"C:\child.vhdx", [(@"C:\child.vhdx", child), (@"C:\base.vhdx", Details(@"C:\base.vhdx"))], false, false)), null);
    }

    private static void Refused(CloneSource vm, string? part)
    {
        var refusal = VmCloneRules.SourceRefusal(vm);
        if (part is null) Assert.Null(refusal); else Assert.Contains(part, refusal);
    }

    // ── Name and folder ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("New", null)]
    [InlineData("  ", "Enter a name")]
    [InlineData("a:b", "cannot contain")]
    [InlineData(" machine ", "already exists")]
    public void A_name_is_checked(string name, string? part)
    {
        var refusal = VmCloneRules.NameRefusal(name, ["Machine"]);
        if (part is null) Assert.Null(refusal); else Assert.Contains(part, refusal);
    }

    [Fact]
    public void A_name_is_at_most_as_long_as_hyper_v_accepts()
    {
        Assert.Null(VmCloneRules.NameRefusal(new string('a', 100), []));
        Assert.NotNull(VmCloneRules.NameRefusal(new string('a', 101), []));
    }

    [Fact]
    public void The_name_offered_can_always_be_used()
    {
        Assert.Equal("Machine copy", VmCloneRules.DefaultName("Machine", ["Machine"]));
        Assert.Equal("Machine copy 2", VmCloneRules.DefaultName("Machine", ["Machine", "machine COPY"]));
        Assert.Null(VmCloneRules.NameRefusal(VmCloneRules.DefaultName(new string('a', 100), []), []));
        Assert.Equal("a-b copy", VmCloneRules.DefaultName("a:b", []));
    }

    [Theory]
    [InlineData(@"D:\VMs", null)]
    [InlineData("", "Choose a folder")]
    [InlineData("VMs", "full path")]
    [InlineData(@"\\server\share", "in this PC")]
    public void The_folder_is_a_full_path_on_this_pc(string path, string? part)
    {
        var refusal = VmCloneRules.PathRefusal(path);
        if (part is null) Assert.Null(refusal); else Assert.Contains(part, refusal);
    }

    [Fact]
    public void Only_a_fixed_disk_needs_its_full_size()
    {
        Assert.Null(VmCloneRules.SpaceRefusal(Vm(Disk(@"C:\a.vhdx")), Gigabyte));
        var both = Vm(Disk(@"C:\a.vhdx"), Disk(@"C:\b.vhdx", details: Details(@"C:\b.vhdx", DiskDetails.Fixed, 2 * Gigabyte)));
        Assert.Contains("Not enough space", VmCloneRules.SpaceRefusal(both, 2 * Gigabyte));
        Assert.Null(VmCloneRules.SpaceRefusal(both, 2 * Gigabyte + 8 * Megabyte));
        Assert.NotNull(VmCloneRules.SpaceRefusal(both, null));
    }

    // ── Disks ────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_new_disk_has_the_size_of_the_current_file_and_the_kind_of_the_first()
    {
        const string checkpoint = @"C:\Old\data_0A1B.avhdx", first = @"C:\Old\data.vhd";
        var disk = new CloneDisk("place", checkpoint,
            [(checkpoint, Details(checkpoint, DiskDetails.Differencing, 60 * Gigabyte, 2 * Megabyte, 512, first)),
             (first, Details(first, DiskDetails.Fixed, 40 * Gigabyte, 1 * Megabyte, 4096))], false, false);

        Assert.Equal(new NewDisk("place", checkpoint, @"D:\New\data.vhdx", DiskDetails.Fixed, 60 * Gigabyte, Megabyte, 4096, 4096),
            Assert.Single(VmCloneRules.NewDisks(Vm(disk), @"D:\New")));
    }

    [Fact]
    public void A_disk_that_depends_on_another_keeps_its_own_name()
    {
        var disk = new CloneDisk("p", @"C:\child.vhdx", [(@"C:\child.vhdx", Details(@"C:\child.vhdx", DiskDetails.Differencing)),
            (@"C:\base.vhdx", Details(@"C:\base.vhdx"))], false, false);
        Assert.Equal(@"D:\child.vhdx", Assert.Single(VmCloneRules.NewDisks(Vm(disk), @"D:\")).Path);
    }

    [Fact]
    public void New_disks_are_named_after_the_new_vm() =>
        Assert.Equal([@"D:\N\Lab.vhdx", @"D:\N\Lab-Data.vhdx", @"D:\N\other.vhdx", @"D:\N\Lab (2).vhdx"],
            VmCloneRules.NewDisks(Vm(Disk(@"C:\Machine\Machine.vhdx"), Disk(@"C:\Machine\machine-Data.vhdx"),
                Disk(@"C:\Machine\other.vhdx"), Disk(@"C:\2\Machine.vhdx")), @"D:\N", "Lab").Select(d => d.Path));

    [Fact]
    public void Disks_with_one_file_name_get_different_files() =>
        Assert.Equal([@"D:\N\disk.vhdx", @"D:\N\DISK (2).vhdx"],
            VmCloneRules.NewDisks(Vm(Disk(@"C:\1\disk.vhdx"), Disk(@"C:\2\DISK.vhd")), @"D:\N").Select(d => d.Path));

    [Theory]
    [InlineData(32 * Megabyte, 32 * Megabyte)]
    [InlineData(256 * Megabyte, 256 * Megabyte)]
    [InlineData(512 * Megabyte, 0)]
    [InlineData(512 * 1024, 0)]
    [InlineData(3 * Megabyte, 0)]
    public void A_block_size_vhdx_cannot_have_is_left_to_hyper_v(long block, long expected) =>
        Assert.Equal(expected, VmCloneRules.NewDisks(Vm(Disk(@"C:\a.vhdx", details: Details(@"C:\a.vhdx", block: block))), "")[0].BlockSize);

    [Fact]
    public void Each_entry_of_the_copy_gets_the_disk_for_its_slot()
    {
        var disks = VmCloneRules.NewDisks(Vm(Disk(@"C:\a.vhdx", @"CTRL\0\0\L"), Disk(@"C:\b.vhdx", @"CTRL\0\1\L")), @"D:\");
        // The slot decides over the file, and the file is used when the slot is unknown.
        Assert.Equal(@"D:\b.vhdx", VmCloneRules.DiskFor(disks, @"Microsoft:NEW-ID\ctrl\0\1\L", @"C:\a.vhdx")?.Path);
        Assert.Equal(@"D:\a.vhdx", VmCloneRules.DiskFor(disks, @"Microsoft:NEW-ID\other\0\1\L", @"c:\A.vhdx")?.Path);
        Assert.Null(VmCloneRules.DiskFor(disks, @"Microsoft:NEW-ID\other\0\1\L", @"C:\c.vhdx"));
    }

    [Fact]
    public void A_copy_that_names_any_other_file_is_not_accepted()
    {
        var disks = VmCloneRules.NewDisks(Vm(Disk(@"C:\a.vhdx"), Disk(@"C:\b.vhdx")), @"D:\");
        Assert.True(VmCloneRules.UsesOnly([@"D:\b.vhdx", @"d:\A.vhdx"], disks));
        Assert.False(VmCloneRules.UsesOnly([@"D:\a.vhdx", @"C:\b.vhdx"], disks));
        Assert.False(VmCloneRules.UsesOnly([@"D:\a.vhdx"], disks));
        Assert.False(VmCloneRules.UsesOnly([@"D:\a.vhdx", @"D:\b.vhdx", @"C:\b.vhdx"], disks));
        Assert.False(VmCloneRules.UsesOnly([@"D:\a.vhdx", @"D:\a.vhdx"], disks));
    }

    // ── Summary ──────────────────────────────────────────────────────────────────

    [Fact]
    public void The_summary_says_what_is_copied()
    {
        var vm = Vm(Disk(@"C:\a.vhdx"), Disk(@"C:\b.vhdx"), Disk(@"C:\c.vhdx", details: Details(@"C:\c.vhdx", DiskDetails.Fixed, 40 * Gigabyte)))
            with { HasVirtualTpm = true, StartsWithPc = true };
        Assert.Equal(
        [
            ("Processors", "4"), ("Memory", "4 GB at start, 2–8 GB dynamic"), ("Network adapters", "2 · Lab"),
            ("Disks", "3 · 2 × 127 GB dynamic, 40 GB fixed"), ("Virtual TPM", "Yes"), ("Automatic start", "Always, with this PC"),
        ], VmCloneRules.Copied(vm));
    }

    // The clone keeps the original's key protector, so the original's certificates must be what opens it.
    [Fact]
    public void The_help_says_the_virtual_tpm_keeps_the_identity_of_the_original()
    {
        Assert.Contains("A virtual TPM keeps the identity of the original, and the certificates of the original on this PC open it.",
            VmCloneRules.HelpText);
    }

    [Fact]
    public void The_summary_says_which_devices_are_left_out()
    {
        Assert.Empty(VmCloneRules.LeftOut(Vm()));
        Assert.Equal(["1 directly assigned device", "2 virtual Fibre Channel adapters"],
            VmCloneRules.LeftOut(Vm() with { AssignedDevices = 1, FibreChannelAdapters = 2 }));
    }
}
