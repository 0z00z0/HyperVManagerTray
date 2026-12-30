using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>What a VM may be renamed to, and what happens to its disk files.</summary>
public sealed class VmRenameRulesTests
{
    [Theory]
    [InlineData("New", true, null)]
    [InlineData("  New ", true, null)]
    [InlineData("machine", true, null)]              // case alone
    [InlineData(" Machine ", false, null)]           // unchanged is no mistake
    [InlineData("", false, "Enter a name")]
    [InlineData("a/b", false, "cannot contain")]
    [InlineData("other", false, "already exists")]
    public void A_name_is_checked(string name, bool accepted, string? part)
    {
        var (ok, refusal) = VmRenameRules.Check(name, "Machine", ["Other"]);
        Assert.Equal(accepted, ok);
        if (part is null) Assert.Null(refusal); else Assert.Contains(part, refusal);
    }

    [Theory]
    [InlineData("Off", false, null)]
    [InlineData("Off", true, "checkpoints")]
    [InlineData("Saved", false, "shut down")]
    [InlineData("Running", false, "shut down")]
    [InlineData("Unknown", false, "shut down")]
    public void Disk_files_are_renamed_only_for_a_vm_that_is_off(string state, bool checkpoints, string? part)
    {
        var refusal = VmRenameRules.DiskRefusal(state, checkpoints);
        if (part is null) Assert.Null(refusal); else Assert.Contains(part, refusal);
    }

    [Theory]
    [InlineData(@"C:\x\MACHINE-Data.VHDX", true)]
    [InlineData(@"C:\x\Machine.vhd", true)]
    [InlineData(@"C:\Machine\data.vhdx", false)]     // the folder alone
    [InlineData(@"C:\x\Machine_0A1B.avhdx", false)]
    [InlineData(@"C:\x\Machine.vhds", false)]
    public void Only_an_ordinary_disk_file_with_the_name_in_it_counts(string file, bool expected) =>
        Assert.Equal(expected, VmRenameRules.IsNamedAfter(file, "Machine"));

    [Fact]
    public void A_vm_without_a_name_names_no_file() => Assert.False(VmRenameRules.IsNamedAfter(@"C:\x\a.vhdx", ""));

    [Fact]
    public void The_new_name_goes_into_the_file_name_and_nowhere_else() =>
        Assert.Equal([new DiskNameChange(@"C:\Machine\machine-Data.VHDX", @"C:\Machine\Lab-Data.VHDX", null)],
            Changes("Lab", [], @"C:\Machine\machine-Data.VHDX", @"C:\Machine\other.vhdx"));

    [Fact]
    public void A_name_that_is_taken_is_left_alone()
    {
        var change = Assert.Single(Changes("Lab", [@"C:\Lab.vhdx"], @"C:\Machine.vhdx"));
        Assert.Contains("Lab.vhdx already exists", change.Kept);
        Assert.Contains("keeps its name", change.Text);
    }

    [Fact]
    public void Two_files_never_get_one_name()
    {
        var changes = VmRenameRules.DiskChanges([new(@"C:\aa.vhdx", null), new(@"C:\ab.vhdx", null)], "a", "b", _ => false);
        Assert.Equal([true, false], changes.Select(c => c.Kept is null));
    }

    [Fact]
    public void A_change_of_case_is_not_taken_by_the_file_itself() =>
        Assert.Null(Assert.Single(Changes("MACHINE", [@"C:\Machine.vhdx", @"C:\MACHINE.vhdx"], @"C:\Machine.vhdx")).Kept);

    [Fact]
    public void A_file_whose_name_stays_the_same_is_no_change() => Assert.Empty(Changes("Machine", [], @"C:\Machine.vhdx"));

    [Fact]
    public void A_file_that_something_else_uses_is_kept() =>
        Assert.Equal("in use", Assert.Single(VmRenameRules.DiskChanges([new(@"C:\Machine.vhdx", "in use")], "Machine", "Lab", _ => false)).Kept);

    private static IReadOnlyList<DiskNameChange> Changes(string name, string[] there, params string[] files) =>
        VmRenameRules.DiskChanges(files.Select(f => new VmDiskFile(f, null)), "Machine", name, there.Contains);

    // ── The file and the VM stay together ────────────────────────────────────────

    private static readonly DiskNameChange Disk = new(@"C:\old.vhdx", @"C:\new.vhdx", null);

    /// <param name="moves">How many moves work before one fails.</param>
    private static (string File, string? Error) Rename(Action repoint, string? pointsAt, int moves = 9)
    {
        var file = Disk.From;
        try
        {
            VmRenameRules.RenameDisk(Disk, (from, to) =>
            {
                if (moves-- == 0) throw new IOException("in use");
                Assert.Equal(file, from);
                file = to;
            }, repoint, () => pointsAt ?? throw new IOException("no answer"));
            return (file, null);
        }
        catch (VmTransferException ex) { return (file, ex.Message); }
    }

    private static void Refuse() => throw new VmTransferException("refused");

    [Fact]
    public void A_renamed_file_stays_when_hyper_v_accepts_it() => Assert.Equal((Disk.To, null), Rename(() => { }, Disk.From));

    [Fact]
    public void A_file_that_cannot_be_moved_is_named_and_the_vm_is_left_alone()
    {
        var asked = false;
        var (file, error) = Rename(() => asked = true, null, moves: 0);
        Assert.Equal((Disk.From, false), (file, asked));
        Assert.Contains("old.vhdx was not renamed", error);
    }

    [Theory]
    [InlineData(@"C:\old.vhdx")]
    [InlineData(null)]                               // Hyper-V does not say
    public void A_file_gets_its_old_name_back_when_hyper_v_refuses(string? pointsAt)
    {
        var (file, error) = Rename(Refuse, pointsAt);
        Assert.Equal(Disk.From, file);
        Assert.Contains("old.vhdx was not renamed", error);
    }

    [Fact]
    public void A_file_the_vm_already_uses_is_not_moved_back() => Assert.Equal((Disk.To, null), Rename(Refuse, @"c:\NEW.vhdx"));

    [Fact]
    public void A_file_that_cannot_get_its_old_name_back_is_said_so()
    {
        var (file, error) = Rename(Refuse, Disk.From, moves: 1);
        Assert.Equal(Disk.To, file);
        Assert.Contains(@"until C:\new.vhdx is renamed back to old.vhdx", error);
    }
}
