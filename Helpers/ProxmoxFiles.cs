using System.Text;

namespace HyperVManagerTray.Helpers;

/// <summary>What Proxmox needs to know about a VM. <paramref name="Disks"/> holds paths, boot disk first.</summary>
public sealed record VmHardware(string Id, string Name, string State, int Generation, int Processors, long MemoryMb,
    bool DynamicMemory, bool SecureBoot, bool HasVirtualTpm, int Checkpoints, IReadOnlyList<string> Disks, int NetworkCards);

/// <summary>The guest system, as far as Proxmox tells them apart.</summary>
public enum ProxmoxGuest { Windows11, Windows10, Linux, Other }

/// <param name="StagedVirtIo">Move Windows to VirtIO in two steps, rather than keep compatible hardware.</param>
public sealed record ProxmoxOptions(ProxmoxGuest Guest, bool StagedVirtIo);

/// <summary>Writes the script and the instructions that recreate a VM on Proxmox VE. Pure.</summary>
public static class ProxmoxFiles
{
    public const string ScriptName       = "create-vm.sh";
    public const string InstructionsName = "instructions.txt";
    public const string CheckedVersion   = "9.3.1";
    public const int    MostDisks        = 6;   // sata0 to sata5

    private const string IsoName = "virtio-win-0.1.302.iso";
    private const string IsoUrl  =
        "https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/archive-virtio/virtio-win-0.1.302-1/" + IsoName;

    public static readonly string ExportText = VmTransferRules.Bullets(
        "Copies the VM's disks unchanged.",
        "Adds a script that creates the VM on a Proxmox server, and instructions to follow there.");

    public static readonly string TpmWarning = VmTransferRules.Bullets(
        "The contents of the VM's virtual TPM cannot be moved to Proxmox.",
        "The app cannot see whether Windows in the VM uses BitLocker.",
        "If it does: save the recovery key outside the VM, suspend BitLocker inside the VM, and shut the VM down "
      + "fully before exporting.",
        "Without these steps Windows asks for the recovery key on Proxmox. Without the key, the data cannot be opened.");

    /// <summary>Why the VM cannot be exported to Proxmox, or null when it can.</summary>
    public static string? Refusal(VmHardware vm) => vm switch
    {
        { State: "Unknown" } => $"The state of {vm.Name} could not be read, so it was not exported.",
        { State: "Saved" } => $"{vm.Name} is saved. Proxmox cannot open its saved memory. Start it, then shut it down fully.",
        { State: not "Off" } => $"{vm.Name} is not stopped (its state is {vm.State}). Shut it down first.",
        { Checkpoints: > 0 } => $"{vm.Name} has checkpoints. Its disks are not complete without them. Apply or delete them in Hyper-V Manager first.",
        { Disks.Count: 0 } => $"{vm.Name} has no virtual hard disk to export.",
        { Disks.Count: > MostDisks } => $"{vm.Name} has more than {MostDisks} disks, which the Proxmox script cannot attach.",
        _ => null,
    };

    /// <summary>The name disk <paramref name="index"/> gets beside the script: safe in a shell command.</summary>
    public static string DiskName(VmHardware vm, int index) =>
        $"disk-{index}{Path.GetExtension(vm.Disks[index]).ToLowerInvariant()}";

    /// <summary><paramref name="name"/> as Proxmox accepts it: letters, digits and dashes.</summary>
    public static string ProxmoxName(string name)
    {
        var text = new StringBuilder();
        foreach (var c in name)
            if (char.IsAsciiLetterOrDigit(c)) text.Append(c);
            else if (text.Length > 0 && text[^1] != '-') text.Append('-');
        var result = text.ToString(0, Math.Min(text.Length, 60)).Trim('-');
        return result.Length == 0 ? "imported-vm" : result;
    }

    private static bool Staged(ProxmoxOptions options) =>
        options is { StagedVirtIo: true, Guest: ProxmoxGuest.Windows11 or ProxmoxGuest.Windows10 };

    private static string GuestType(ProxmoxGuest guest) => guest switch
    {
        ProxmoxGuest.Windows11 => "win11",
        ProxmoxGuest.Windows10 => "win10",
        ProxmoxGuest.Linux     => "l26",
        _                      => "other",
    };

    // bash reads a carriage return as part of a word, so the script has line feeds only.
    public static string Script(VmHardware vm, ProxmoxOptions options)
    {
        var firmware = vm.Generation == 2
            ? $"--bios ovmf --machine q35 --efidisk0 \"$STORAGE:1,efitype=4m,pre-enrolled-keys={(vm.SecureBoot ? 1 : 0)}\""
            : "--bios seabios";
        var tpm     = vm.HasVirtualTpm ? " --tpmstate0 \"$STORAGE:1,version=v2.0\"" : "";
        var cards   = string.Concat(Enumerable.Range(0, vm.NetworkCards).Select(n => $" --net{n} \"e1000,bridge=$BRIDGE\""));
        var disks   = string.Join(" ", Enumerable.Range(0, vm.Disks.Count).Select(i => DiskName(vm, i)));

        return $$"""
            #!/bin/bash
            # Creates this virtual machine on Proxmox VE. Run as root on the Proxmox server,
            # from the folder that holds the disks. See {{InstructionsName}}.
            set -euo pipefail

            # Number of the new VM. No other VM or container on the server may have it.
            VMID=900
            # Storage for the VM's disks. "pvesm status" lists the names.
            STORAGE="local-lvm"
            # Storage for the driver ISO. It must accept ISO images.
            ISO_STORAGE="local"
            # Network bridge the VM is connected to.
            BRIDGE="vmbr0"
            # Memory in MiB, and number of processor cores.
            MEMORY={{vm.MemoryMb}}
            CORES={{vm.Processors}}
            # staged: compatible hardware first, then VirtIO once Windows has the drivers.
            # compatible: SATA disk and e1000 network card, no driver steps.
            MODE="{{(Staged(options) ? "staged" : "compatible")}}"

            ISO="{{IsoName}}"
            ISO_URL="{{IsoUrl}}"
            DISKS="{{disks}}"

            stop() { echo "STOPPED: $1" >&2; exit 1; }

            is_stopped() { [ "$(qm status "$VMID")" = "status: stopped" ]; }

            import_disk() {   # file, target such as sata0
              if qm disk import "$VMID" "$1" "$STORAGE" --target-disk "$2"; then return; fi
              echo "The disk was not accepted as it is. Converting it first; this needs as much free space again."
              local format=vhdx
              case "$1" in *.vhd) format=vpc ;; esac
              qemu-img convert -p -f "$format" -O qcow2 "$1" "$1.qcow2"
              qm disk import "$VMID" "$1.qcow2" "$STORAGE" --target-disk "$2"
              rm -- "$1.qcow2"
            }

            finish() {
              is_stopped || stop "VM $VMID is not shut down. Shut Windows down, then run: bash {{ScriptName}} finish"
              local config volume line card mac
              config=$(qm config "$VMID")

              if grep -q '^sata0:' <<<"$config"; then
                volume=$(sed -n 's/^sata0: \([^,]*\).*/\1/p' <<<"$config")
                qm disk unlink "$VMID" --idlist sata0
                qm set "$VMID" --scsi0 "$volume" --boot order=scsi0
              elif ! grep -q '^scsi0:' <<<"$config"; then
                stop "The first disk is detached. Web interface: the VM > Hardware, add the unused disk as SCSI 0, put it first under Options > Boot Order, then run: bash {{ScriptName}} finish"
              fi
              if grep -q '^scsi1:' <<<"$config"; then
                qm disk unlink "$VMID" --idlist scsi1 --force 1
              fi
              while read -r line; do
                card=${line%%:*}
                mac=$(sed -n 's/.*e1000=\([0-9A-Fa-f:]*\).*/\1/p' <<<"$line")
                qm set "$VMID" "--$card" "virtio,bridge=$BRIDGE,macaddr=$mac" </dev/null
              done < <(grep '^net[0-9]*:.*e1000=' <<<"$config" || true)
              if grep -q '^ide2:' <<<"$config"; then
                qm set "$VMID" --delete ide2
              fi
              qm set "$VMID" --agent 1
              qm start "$VMID"
              echo "Finished. VM $VMID runs on VirtIO. Do the first-start checks in {{InstructionsName}}."
            }

            command -v qm >/dev/null || stop "This is not a Proxmox VE server."
            if [ "${1:-}" = "finish" ]; then finish; exit; fi

            case "$MODE" in staged|compatible) ;; *) stop "MODE must be staged or compatible." ;; esac
            for disk in $DISKS; do [ -f "$disk" ] || stop "$disk is missing from this folder."; done
            if qm status "$VMID" >/dev/null 2>&1; then stop "VM $VMID exists already. Choose another VMID."; fi

            qm create "$VMID" --name "{{ProxmoxName(vm.Name)}}" --ostype {{GuestType(options.Guest)}} \
              --memory "$MEMORY" --cores "$CORES" --scsihw virtio-scsi-single \
              {{firmware}}{{tpm}}{{cards}}

            number=0
            for disk in $DISKS; do
              import_disk "$disk" "sata$number"
              number=$((number + 1))
            done
            qm set "$VMID" --boot order=sata0

            if [ "$MODE" = "compatible" ]; then
              echo "Finished. Start the VM with: qm start $VMID"
              exit
            fi

            isos=$(pvesm list "$ISO_STORAGE" --content iso)
            if ! grep -qF "$ISO" <<<"$isos"; then
              pvesh create "/nodes/$(hostname)/storage/$ISO_STORAGE/download-url" \
                --content iso --filename "$ISO" --url "$ISO_URL"
            fi
            qm set "$VMID" --ide2 "$ISO_STORAGE:iso/$ISO,media=cdrom" --scsi1 "$STORAGE:1"
            qm start "$VMID"

            cat <<TEXT

            VM $VMID is starting. Open its Console in the web interface and do this in Windows:
              1. Run virtio-win-guest-tools.exe from the CD drive.
              2. Open Disk Management. An extra 1 GB disk must be listed. Leave it as it is.
              3. Open Device Manager. No device may have a warning sign.
              4. Run as administrator: shutdown /s /t 0
            This script waits until the VM is shut down. If the connection to the server is lost,
            shut Windows down and run: bash {{ScriptName}} finish
            TEXT

            until is_stopped; do sleep 10; done
            read -r -p "Was the extra 1 GB disk listed in Disk Management? Type yes to go on: " answer
            [ "$answer" = "yes" ] || stop "Start the VM, repeat the steps, then run: bash {{ScriptName}} finish"
            finish

            """.ReplaceLineEndings("\n");
    }

    public static string Instructions(VmHardware vm, ProxmoxOptions options)
    {
        var staged = Staged(options);
        var text   = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append("\r\n");
        void Heading(string heading) { Line(); Line(heading); Line(new string('-', heading.Length)); }
        int step = 0;
        void Step(string line) => Line($"{++step}. {line}");

        Line($"Moving {vm.Name} to Proxmox VE");
        Line();
        Line($"Commands were checked against the Proxmox VE {CheckedVersion} manual.");
        Line("[documented] The command and its options are in the manual.");
        Line("[untested] The manual does not show this exact use. It has not been tried.");
        Line("No command here has been run on a Proxmox server before.");

        Heading("What is in the folder");
        for (int i = 0; i < vm.Disks.Count; i++)
            Line($"{DiskName(vm, i)}: an unchanged copy of {Path.GetFileName(vm.Disks[i])}{(i == 0 ? ", the disk the VM starts from" : "")}");
        Line($"{ScriptName}: creates the VM on Proxmox");
        Line();
        Line($"The VM gets {vm.Processors} processor cores, {vm.MemoryMb} MiB of memory and {vm.NetworkCards} network card(s) with new MAC addresses.");
        if (vm.DynamicMemory) Line("It used dynamic memory in Hyper-V. The figure is its start-up memory; raise MEMORY in the script if that is too little.");
        Line("VLAN numbers and fixed IP addresses are not moved. Set them again on Proxmox and in the VM.");
        if (vm.Disks.Count > 1) Line("If the VM does not start from disk-0, change the order of the names after DISKS= in the script.");

        if (vm.HasVirtualTpm)
        {
            Heading("Virtual TPM and BitLocker");
            Line("Proxmox gives this VM a new, empty TPM. The old TPM contents are not included.");
            Line("If Windows uses BitLocker, do this in Hyper-V BEFORE exporting:");
            Line("- Save the recovery key outside the VM.");
            Line("- Run as administrator: manage-bde -protectors -disable C: -rebootcount 0");
            Line("- Run as administrator: shutdown /s /t 0");
            Line("Without these steps Windows asks for the recovery key. Without the key, the data cannot be opened.");
            Line("If they were not done, start the VM in Hyper-V, do them, and export again.");
            Line("While BitLocker is suspended, anyone with the exported disk can read it. Keep it in a safe place.");
        }

        Heading("Steps");
        Step("Copy the whole folder to the Proxmox server, to a place with room for the disks. From Windows:");
        Line("   scp -r <this folder> root@<server>:/var/lib/vz/");
        Step("Open a shell on the server. Web interface: choose the server in the list, then Shell.");
        Step("Find the names of the storage and the bridge.");
        Line("   pvesm status   [documented]");
        Line("   Web interface: Datacenter > Storage, and the server > System > Network.");
        Step($"Open {ScriptName} and set VMID, STORAGE, ISO_STORAGE and BRIDGE at the top.");
        Line($"   nano {ScriptName}");
        Step("Run the script from the folder.");
        Line($"   bash {ScriptName}");
        if (staged)
        {
            Step("Wait until the script says that the VM is starting. Open the VM in the web interface, then Console.");
            Step("Do the four steps the script shows: run virtio-win-guest-tools.exe from the CD drive, check that an extra 1 GB disk is listed in Disk Management, check Device Manager, then shut down with: shutdown /s /t 0");
            Step("Answer yes in the shell. The script moves the first disk and the network cards to VirtIO, removes the extra disk and the CD, and starts the VM.");
            Line($"   If the shell was closed: bash {ScriptName} finish");
        }
        else
        {
            Step("Start the VM, and open it in the web interface, then Console.");
            Line("   qm start <VMID>   [documented]");
        }

        Heading("First-start checks");
        Line("- The system starts and signing in works.");
        Line("- Every disk is there. In Windows, set an offline disk online in Disk Management.");
        Line("- The network works. The network card is new to the system, so a fixed IP address has to be set again.");
        if (vm.HasVirtualTpm)
        {
            Line("- If BitLocker was suspended, run as administrator: manage-bde -protectors -enable C:");
            Line("- Restart, and check that Windows starts without asking for the recovery key.");
        }
        Line("- Keep the original VM until all of this has succeeded. Do not run both at the same time.");

        Heading("What the script runs");
        Line("qm create, qm set, qm config, qm status, qm start   [documented]");
        Line("qm disk import <VMID> <file> <storage> --target-disk sata0   [documented; untested with VHDX files]");
        Line("qemu-img convert -p -f vhdx -O qcow2 <file> <file>.qcow2   [documented; runs only if the import is refused]");
        if (staged)
        {
            Line("pvesm list <storage> --content iso   [documented]");
            Line("pvesh create /nodes/<server>/storage/<storage>/download-url --content iso --filename <name> --url <address>   [untested]");
            Line("qm disk unlink <VMID> --idlist scsi1 --force 1   [documented]");
            Line("qm set <VMID> --scsi0 <volume> --boot order=scsi0   [documented; untested for moving a disk]");
        }

        Heading("If something goes wrong");
        Line("The disk import stops with an error");
        Line("   The script converts the disk and tries again. If that fails too, check the free space.");
        Line("   Remove the unfinished VM before a new attempt: web interface, the VM > More > Remove.");
        if (staged)
        {
            Line("The driver ISO is not downloaded");
            Line("   Web interface: the ISO storage > ISO Images > Download from URL. Then remove the VM and run the script again.");
            Line($"   {IsoUrl}");
            Line("Windows stops with INACCESSIBLE BOOT DEVICE after the change to VirtIO");
            Line("   Web interface: the VM > Hardware. Detach the first disk, add it again as SATA 0, and put it first under Options > Boot Order.");
            Line("   Attach the driver ISO and a new 1 GB SCSI disk, start the VM, and repeat the steps in Windows.");
        }
        if (vm.Generation == 2)
        {
            Line("The console shows \"UEFI Interactive Shell\" instead of the system");
            Line("   Type exit. Choose Boot Maintenance Manager > Boot Options > Add Boot Option.");
            Line("   For Windows choose EFI/Microsoft/Boot/bootmgfw.efi, and move the new entry first.");
            Line("The system still does not start");
            Line("   Try the older machine type: qm set <VMID> --delete machine   [documented option; untested here]");
        }
        Line("There is no network");
        Line("   Check BRIDGE, and set the VLAN number: web interface, the VM > Hardware > Network Device.");

        if (!staged)
        {
            Heading("Appendix: changing to VirtIO later");
            Line("VirtIO disks and network cards are faster than the compatible ones.");
            Line("Windows must have the drivers first, or it stops with INACCESSIBLE BOOT DEVICE:");
            Line("- Download the driver ISO: web interface, the ISO storage > ISO Images > Download from URL.");
            Line($"  {IsoUrl}");
            Line("- Attach it as a CD drive, and add a 1 GB SCSI disk to the VM. Start Windows.");
            Line("- Run virtio-win-guest-tools.exe from the CD, and check that the extra disk is listed in Disk Management.");
            Line("- Shut down with: shutdown /s /t 0");
            Line("Most Linux systems have the drivers already.");
            Line("Then, with the VM shut down, in the web interface under the VM > Hardware:");
            Line("- Remove the extra disk and the CD drive.");
            Line("- Detach the first disk, add it again as SCSI 0, and put it first under Options > Boot Order.");
            Line("- Change the model of the network card to VirtIO.");
        }
        return text.ToString();
    }
}
