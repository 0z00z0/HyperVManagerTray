using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>What importing the certificate files did, by certificate subject.</summary>
/// <param name="SameNameOnHost">Imported ones whose subject a different certificate here already had.</param>
public sealed record CertificateImport(
    IReadOnlyList<string> Imported, IReadOnlyList<string> AlreadyPresent, IReadOnlyList<string> SameNameOnHost);

/// <param name="Pfx">Encrypted with the export password.</param>
public sealed record CertificateFile(string Name, string Subject, byte[] Pfx);

/// <summary>Moves the host certificates that open a virtual TPM between PCs as password-protected PFX files.
/// One already present is never replaced or removed: every VM here with a virtual TPM depends on it.</summary>
public sealed class GuardianCertificates
{
    public const string HostStoreName = "Shielded VM Local Certificates";

    // The PC's name can follow the subject, so these are matched as a part of it.
    public const string EncryptionSubject = "Shielded VM Encryption Certificate (UntrustedGuardian)";
    public const string SigningSubject    = "Shielded VM Signing Certificate (UntrustedGuardian)";

    private const int WrongPassword = unchecked((int)0x80070056);

    private readonly Func<OpenFlags, X509Store> _open;
    private readonly X509KeyStorageFlags        _keySet;
    private readonly ILogger                    _log;

    public GuardianCertificates(ILogger log)
        : this(flags => Open(HostStoreName, StoreLocation.LocalMachine, flags), X509KeyStorageFlags.MachineKeySet, log) { }

    /// <summary>For tests: any store, and the key set that goes with it.</summary>
    internal GuardianCertificates(Func<OpenFlags, X509Store> open, X509KeyStorageFlags keySet, ILogger log)
    {
        _open   = open;
        _keySet = keySet;
        _log    = log;
    }

    private static X509Store Open(string name, StoreLocation location, OpenFlags flags)
    {
        var store = new X509Store(name, location);
        try { store.Open(flags); return store; }
        catch { store.Dispose(); throw; }
    }

    public static IReadOnlyList<string> FilesIn(string folder) => Directory.GetFiles(folder, "*.pfx");

    /// <summary>Every certificate that can open a virtual TPM on this PC, as files not yet written.
    /// Several can share a subject after an earlier import, and which one a VM uses cannot be told, so all go.</summary>
    /// <exception cref="VmTransferException">One is missing, or its private key may not leave this PC.</exception>
    public IReadOnlyList<CertificateFile> Read(string password)
    {
        X509Certificate2Collection all;
        try
        {
            using var store = _open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            all = store.Certificates;
        }
        catch (CryptographicException ex)
        {
            throw new VmTransferException("The certificates that open the virtual TPM could not be read on this PC. Nothing was exported.", ex);
        }

        try
        {
            return [.. ReadMatching(all, EncryptionSubject, "Shielded VM Encryption Certificate", password),
                    .. ReadMatching(all, SigningSubject,    "Shielded VM Signing Certificate",    password)];
        }
        finally { foreach (var c in all) c.Dispose(); }
    }

    private List<CertificateFile> ReadMatching(X509Certificate2Collection all, string subject, string fileName, string password)
    {
        var files    = new List<CertificateFile>();
        var matching = all.Where(c => c.Subject.Contains(subject, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching.Count == 0)
            throw new VmTransferException($"The certificate \"{subject}\" is not on this PC, so the virtual TPM could not be opened elsewhere. Nothing was exported.");

        for (int i = 0; i < matching.Count; i++)
        {
            var name = i == 0 ? $"{fileName}.pfx" : $"{fileName} {i + 1}.pfx";
            try
            {
                if (!matching[i].HasPrivateKey) throw new CryptographicException("No private key.");
                files.Add(new(name, matching[i].Subject,
                    matching[i].ExportPkcs12(Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, password)));
            }
            catch (CryptographicException ex)
            {
                _log.LogWarning("Certificate export: '{Subject}' failed, private key not exportable", matching[i].Subject);
                throw new VmTransferException(
                    $"The private key of \"{subject}\" is missing or marked as not exportable on this PC. Without it the virtual TPM cannot be opened elsewhere. Nothing was exported.", ex);
            }
        }
        return files;
    }

    /// <summary>Writes what <see cref="Read"/> returned into <paramref name="folder"/>. Never overwrites a file.</summary>
    /// <exception cref="VmTransferException">A file could not be written.</exception>
    public void Write(string folder, IReadOnlyList<CertificateFile> files)
    {
        try
        {
            foreach (var (name, subject, pfx) in files)
            {
                using (var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write))
                    file.Write(pfx);
                _log.LogInformation("Certificate export: '{Subject}' written", subject);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VmTransferException("The certificates that open the virtual TPM could not be saved with the VM. "
                + $"The export cannot be used without them, so it is not kept. {ex.Message}", ex);
        }
    }

    /// <summary>Adds the certificates in <paramref name="folder"/> that this PC does not have. Every file is
    /// opened before the store is touched, so a wrong password changes nothing.</summary>
    /// <exception cref="VmTransferException">The password is wrong, or a file cannot be read.</exception>
    public CertificateImport Import(string folder, string password)
    {
        var files = new List<(string Path, string Subject, string Thumbprint)>();
        foreach (var path in FilesIn(folder))
        {
            using var certificate = Load(path, password, X509KeyStorageFlags.EphemeralKeySet);
            if (!certificate.HasPrivateKey)
                throw new VmTransferException($"{Path.GetFileName(path)} holds no private key, so it cannot open the virtual TPM. Nothing was imported.");
            files.Add((path, certificate.Subject, certificate.Thumbprint));
        }

        List<string> imported = [], present = [], sameName = [];
        using var store = _open(OpenFlags.ReadWrite);
        foreach (var (path, subject, thumbprint) in files)
        {
            var existing = store.Certificates;
            if (existing.Any(c => c.Thumbprint == thumbprint))
            {
                present.Add(subject);
                _log.LogInformation("Certificate import: '{Subject}' already present, left as it is", subject);
                continue;
            }
            if (existing.Any(c => c.Subject == subject)) sameName.Add(subject);

            // Exportable, or the VM could never be moved on from this PC.
            using var certificate = Load(path, password,
                _keySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
            store.Add(certificate);
            imported.Add(subject);
            _log.LogInformation("Certificate import: '{Subject}' imported", subject);
        }
        return new CertificateImport(imported, present, sameName);
    }

    private static X509Certificate2 Load(string path, string password, X509KeyStorageFlags flags)
    {
        try { return X509CertificateLoader.LoadPkcs12FromFile(path, password, flags); }
        catch (CryptographicException ex) when (ex.HResult == WrongPassword)
        {
            throw new VmTransferException("The password does not open the certificate files. Nothing was imported.", ex);
        }
        catch (CryptographicException ex)
        {
            throw new VmTransferException($"{Path.GetFileName(path)} could not be read. Nothing was imported.", ex);
        }
    }
}
