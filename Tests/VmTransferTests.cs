using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>Export and import guards, on generated certificates in a throwaway store.</summary>
public sealed class VmTransferTests : IDisposable
{
    private const string Password = "correct horse battery";

    private readonly string    _folder = Directory.CreateTempSubdirectory("hvt-transfer-").FullName;
    private readonly TestStore _store  = new();
    private readonly LogLines  _log    = new();

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    // ── Refusals ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Running")]
    [InlineData("Paused")]
    [InlineData("Starting")]
    [InlineData("Saved")]
    [InlineData("Unknown")]
    public void A_vm_that_is_not_off_is_not_exported(string state)
    {
        var host = new FakeHost(state);

        var refusal = Assert.Throws<VmTransferException>(() => Exporter(host).Export("id", _folder, null, Ignore, default));

        Assert.Contains("Machine", refusal.Message);
        Assert.False(host.Exported);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public void A_vm_that_is_off_is_exported()
    {
        var host = new FakeHost("Off");

        var export = Exporter(host).Export("id", _folder, null, Ignore, default);

        Assert.True(host.Exported);
        Assert.Equal("Machine", VmExportManifest.ReadFrom(export.Folder).VmName);
    }

    [Theory]
    [InlineData("Off", null)]
    [InlineData("Saved", "Start it, then shut it down fully")]
    [InlineData("Running", "Shut it down first")]
    [InlineData("Paused", "Shut it down first")]
    [InlineData("Unknown", "could not be read")]
    public void Only_a_vm_that_is_off_passes_the_export_rule(string state, string? refusalPart)
    {
        var refusal = VmTransferRules.ExportRefusal("Machine", state);

        if (refusalPart is null) Assert.Null(refusal);
        else Assert.Contains(refusalPart, refusal);
    }

    [Theory]
    [InlineData(@"\\server\share\Machine", "Access is denied. (0x80070005).", true)]
    [InlineData(@"C:\Exports\Machine", "Access is denied. (0x80070005).", false)]
    [InlineData(@"\\server\share\Machine", "There is not enough space on the disk. (0x80070070).", false)]
    public void Only_a_share_that_denies_access_is_explained_by_the_computer_account(string folder, string error, bool explained)
    {
        var message = VmTransferRules.ShareAccessRefusal(folder, error, "EXAMPLE-PC");

        Assert.Equal(explained, message?.Contains("EXAMPLE-PC$") ?? false);
    }

    // ── Certificates ─────────────────────────────────────────────────────────────

    [Fact]
    public void Importing_leaves_every_certificate_already_present_as_it_was()
    {
        _store.Add(GuardianCertificates.EncryptionSubject);
        _store.Add(GuardianCertificates.SigningSubject);
        Certificates().Export(_folder, Password);
        var before = _store.KeysByThumbprint();

        var result = Certificates().Import(_folder, Password);

        Assert.Empty(result.Imported);
        Assert.Equal(2, result.AlreadyPresent.Count);
        // The key container changes when a certificate is replaced by an identical one.
        Assert.Equal(before, _store.KeysByThumbprint());
    }

    [Fact]
    public void A_different_certificate_with_the_same_subject_is_kept_beside_the_imported_one()
    {
        using var other = new TestStore();
        other.Add(GuardianCertificates.EncryptionSubject);
        other.Add(GuardianCertificates.SigningSubject);
        Certificates(other).Export(_folder, Password);
        _store.Add(GuardianCertificates.EncryptionSubject);
        var before = _store.KeysByThumbprint();

        var result = Certificates().Import(_folder, Password);

        var after = _store.KeysByThumbprint();
        Assert.Equal(3, after.Count);
        Assert.All(before, kept => Assert.Equal(kept.Value, after[kept.Key]));
        Assert.Contains(GuardianCertificates.EncryptionSubject, Assert.Single(result.SameNameOnHost));
    }

    [Fact]
    public void An_exported_certificate_opens_only_with_its_password_and_the_password_reaches_no_text()
    {
        const string wrong = "a wrong guess";
        using var newPc = new TestStore();
        _store.Add(GuardianCertificates.EncryptionSubject);
        _store.Add(GuardianCertificates.SigningSubject);
        Certificates().Export(_folder, Password);

        var refusal = Assert.Throws<VmTransferException>(() => Certificates(newPc).Import(_folder, wrong));
        Assert.Empty(newPc.KeysByThumbprint());

        Certificates(newPc).Import(_folder, Password);
        Assert.Equal(_store.KeysByThumbprint().Keys.Order(), newPc.KeysByThumbprint().Keys.Order());
        // Hyper-V has to be able to use the key, and the VM has to be able to move on from this PC.
        Assert.All(newPc.Providers(), p => Assert.Equal(CngProvider.MicrosoftSoftwareKeyStorageProvider.Provider, p));
        using var third = new TestFolder(_folder, "again");
        Certificates(newPc).Export(third.Path, Password);

        Assert.NotEmpty(_log);
        var text = string.Join("\n", [.. _log, refusal.ToString()]);
        Assert.DoesNotContain(Password, text);
        Assert.DoesNotContain(wrong, text);
        Assert.All(_store.KeysByThumbprint().Keys, t => Assert.DoesNotContain(t, text, StringComparison.OrdinalIgnoreCase));
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────────

    private static readonly IProgress<ExportProgress> Ignore = new Progress<ExportProgress>();

    private GuardianCertificates Certificates(TestStore? store = null) =>
        new((store ?? _store).Open, X509KeyStorageFlags.UserKeySet, _log);

    private VmExporter Exporter(IVmTransferHost host) => new(host, Certificates(), _log);

    private sealed class FakeHost(string state) : IVmTransferHost
    {
        public bool Exported { get; private set; }

        public VmTransferFacts Read(string vmId) => new(vmId, "Machine", state, HasVirtualTpm: false);

        public VmHardware ReadHardware(string vmId) => throw new NotSupportedException();

        // An export does not depend on the figures it shows.
        public IReadOnlyList<VmFile> ReadFiles(string vmId) => throw new NotSupportedException();

        public string? ExportVm(string vmId, string folder, IProgress<int> progress, CancellationToken ct)
        {
            Exported = true;
            return null;
        }

        public bool VmExists(string vmId) => false;
        public string DefaultVmFolder() => "";
        public ImportedVm Register(string folder, string? newName, CancellationToken ct) => new("id", "Machine", []);
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; }
        public TestFolder(string parent, string name) => Path = Directory.CreateDirectory(System.IO.Path.Combine(parent, name)).FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class LogLines : List<string>, ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Add(formatter(state, exception) + exception);
    }

    /// <summary>A certificate store with a name of its own, deleted with its private keys afterwards.</summary>
    private sealed class TestStore : IDisposable
    {
        private readonly string _name = $"HVT test {Guid.NewGuid():N}";

        public X509Store Open(OpenFlags flags)
        {
            var store = new X509Store(_name, StoreLocation.CurrentUser);
            store.Open(flags);
            return store;
        }

        public void Add(string subject)
        {
            using var key  = RSA.Create(2048);
            using var made = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
            using var kept = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null,
                X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
            using var store = Open(OpenFlags.ReadWrite);
            store.Add(kept);
        }

        public SortedDictionary<string, string> KeysByThumbprint() =>
            new(Read((c, k) => (c.Thumbprint, k.UniqueName!)).ToDictionary());

        public List<string> Providers() => Read((_, k) => k.Provider!.Provider);

        private List<T> Read<T>(Func<X509Certificate2, CngKey, T> read)
        {
            using var store = Open(OpenFlags.ReadWrite);
            var result = new List<T>();
            foreach (var certificate in store.Certificates)
                using (certificate)
                using (var key = (RSACng)certificate.GetRSAPrivateKey()!)
                    result.Add(read(certificate, key.Key));
            return result;
        }

        public void Dispose()
        {
            Read((_, key) => { key.Delete(); return 0; });
            const int currentUser = 0x10000, delete = 0x10;
            if (!CertUnregisterSystemStore(_name, currentUser | delete)) throw new InvalidOperationException("The test store was not removed.");
        }

        [DllImport("crypt32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertUnregisterSystemStore(string name, int flags);
    }
}
