using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>What the Proxmox export refuses, and what its script asks Proxmox for.</summary>
public sealed class ProxmoxExportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hvt-proxmox-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly ProxmoxOptions Staged = new(ProxmoxGuest.Windows11, StagedVirtIo: true);

    private VmHardware Vm(int generation = 2)
    {
        var disk = Path.Combine(_folder, "source.vhdx");
        File.WriteAllText(disk, "disk contents");
        return new VmHardware("id", "Test machine", "Off", generation, Processors: 3, MemoryMb: 5120, DynamicMemory: false,
            SecureBoot: true, HasVirtualTpm: true, Checkpoints: 0, [disk], NetworkCards: 2);
    }

    [Fact]
    public void Generation_2_gets_uefi_firmware_and_generation_1_a_bios()
    {
        var second = ProxmoxFiles.Script(Vm(generation: 2), Staged);
        Assert.Contains("--bios ovmf --machine q35 --efidisk0", second);
        Assert.DoesNotContain("seabios", second);

        var first = ProxmoxFiles.Script(Vm(generation: 1), Staged);
        Assert.Contains("--bios seabios", first);
        Assert.DoesNotMatch("ovmf|q35|efidisk", first);
    }

    [Theory]
    [InlineData(ProxmoxGuest.Windows11, true, "staged")]
    [InlineData(ProxmoxGuest.Windows10, false, "compatible")]
    [InlineData(ProxmoxGuest.Linux, true, "compatible")]
    public void Every_value_in_the_script_is_filled(ProxmoxGuest guest, bool staged, string mode)
    {
        var script = ProxmoxFiles.Script(Vm(), new ProxmoxOptions(guest, staged));

        var values = Regex.Matches(script, "^([A-Z_]+)=\"?([^\"\n]*)\"?$", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.Equal(["BRIDGE", "CORES", "DISKS", "ISO", "ISO_STORAGE", "ISO_URL", "MEMORY", "MODE", "STORAGE", "VMID"], values.Keys.Order());
        Assert.DoesNotContain("", values.Values);
        Assert.Equal(("3", "5120", "disk-0.vhdx", mode), (values["CORES"], values["MEMORY"], values["DISKS"], values["MODE"]));
        Assert.DoesNotMatch(@"\{\{|\}\}|\r", script);
        Assert.All(Regex.Matches(script, @"\$\{?([A-Z][A-Z_]+)"), use => Assert.Contains(use.Groups[1].Value, values.Keys));
    }

    [Theory]
    [InlineData("Running", 0, "not stopped")]
    [InlineData("Saved", 0, "saved")]
    [InlineData("Off", 1, "checkpoints")]
    public void A_vm_that_is_running_or_saved_or_has_checkpoints_is_refused(string state, int checkpoints, string reason)
    {
        var refusal = Assert.Throws<VmTransferException>(() => Export(Vm() with { State = state, Checkpoints = checkpoints }));

        Assert.Contains(reason, refusal.Message);
        Assert.False(Directory.Exists(Output));
    }

    [Fact]
    public void A_folder_with_something_in_it_is_refused_and_left_alone()
    {
        Directory.CreateDirectory(Output);
        var kept = Path.Combine(Output, "kept.txt");
        File.WriteAllText(kept, "kept");

        Assert.Throws<VmTransferException>(() => Export(Vm()));

        Assert.Equal([kept], Directory.GetFileSystemEntries(Output));
    }

    [Fact]
    public void The_folder_holds_the_unchanged_disk_the_script_and_the_instructions()
    {
        Export(Vm());

        Assert.Equal(["create-vm.sh", "disk-0.vhdx", "instructions.txt"], Directory.GetFiles(Output).Select(Path.GetFileName).Order());
        Assert.Equal("disk contents", File.ReadAllText(Path.Combine(Output, "disk-0.vhdx")));
    }

    private string Output => Path.Combine(_folder, "Test machine for Proxmox");

    private void Export(VmHardware vm) =>
        new ProxmoxExporter(new FakeHost(vm), NullLogger.Instance).Export("id", _folder, Staged, new Progress<ExportProgress>(), default);

    private sealed class FakeHost(VmHardware vm) : IVmTransferHost
    {
        public VmHardware ReadHardware(string vmId) => vm;
        public VmTransferFacts Read(string vmId) => throw new NotSupportedException();
        public IReadOnlyList<VmFile> ReadFiles(string vmId) => throw new NotSupportedException();
        public string? ExportVm(string vmId, string folder, IProgress<int> progress, CancellationToken ct) => throw new NotSupportedException();
        public bool VmExists(string vmId) => throw new NotSupportedException();
        public string DefaultVmFolder() => throw new NotSupportedException();
        public void SetDefaultVmFolder(string folder) => throw new NotSupportedException();
        public ImportedVm Register(string folder, string? newName, Action<string> step, CancellationToken ct) => throw new NotSupportedException();
    }
}
