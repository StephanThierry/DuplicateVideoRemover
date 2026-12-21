using System.Net;
using System.Net.Sockets;
using SMBLibrary;
using SMBLibrary.Client;

namespace deepduplicates;

public sealed record SmbConfig(
    string? Host,
    string? Share,
    string Username,
    string Password,
    string Domain,
    string[] StripPrefixes)
{
    public bool HasDefaultShare => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(Share);

    public static SmbConfig FromEnvironment()
    {
        static string? Env(string k)
        {
            var v = Environment.GetEnvironmentVariable(k);
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        var prefixes = (Env("DVR_SMB_PREFIX") ?? "/videos,/volume1/video")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new SmbConfig(
            Host: Env("DVR_SMB_HOST"),
            Share: Env("DVR_SMB_SHARE"),
            Username: Env("DVR_SMB_USER") ?? "",
            Password: Env("DVR_SMB_PASS") ?? "",
            Domain: Env("DVR_SMB_DOMAIN") ?? "",
            StripPrefixes: prefixes);
    }
}

public sealed record SmbLocation(string Host, string Share, string RelativePath);

public static class SmbFileTransport
{
    public static SmbLocation? TryResolve(string path, SmbConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        // 1. Explicit UNC path: \\host\share\rel\path or //host/share/rel/path
        if (path.StartsWith(@"\\") || path.StartsWith("//"))
        {
            var parts = path.TrimStart('\\', '/').Split(['\\', '/'], 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
                return new SmbLocation(parts[0], parts[1], parts[2].Replace('/', '\\'));
            if (parts.Length == 2)
                return new SmbLocation(parts[0], parts[1], "");
            return null;
        }

        // 2. Configured default SMB host/share with optional prefix stripping
        if (!cfg.HasDefaultShare) return null;

        string norm = path.Replace('\\', '/');
        foreach (var rawPrefix in cfg.StripPrefixes.OrderByDescending(p => p.Length))
        {
            string prefix = rawPrefix.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(prefix)) continue;
            if (norm.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                norm = "";
                break;
            }
            if (norm.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                norm = norm[(prefix.Length + 1)..];
                break;
            }
        }

        string rel = norm.TrimStart('/').Replace('/', '\\');
        return new SmbLocation(cfg.Host!, cfg.Share!, rel);
    }

    public static void Download(SmbLocation loc, SmbConfig cfg, string localPath, CancellationToken ct = default, Action<long, long>? onProgress = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        WithShare(loc.Host, loc.Share, cfg, (client, store) =>
        {
            var status = store.CreateFile(
                out object handle,
                out _,
                loc.RelativePath,
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                SMBLibrary.FileAttributes.Normal,
                ShareAccess.Read,
                CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
                null);

            if (status != NTStatus.STATUS_SUCCESS)
                throw new IOException($"SMB open failed for '{loc.RelativePath}' on \\\\{loc.Host}\\{loc.Share}: {status}");

            try
            {
                long totalBytes = 0;
                if (store.GetFileInformation(out FileInformation fileInfo, handle, FileInformationClass.FileStandardInformation) == NTStatus.STATUS_SUCCESS
                    && fileInfo is FileStandardInformation stdInfo)
                {
                    totalBytes = stdInfo.EndOfFile;
                }

                int chunkSize = Math.Min(1024 * 1024, Math.Max(4096, (int)client.MaxReadSize));
                long offset = 0;
                using var fs = File.Create(localPath);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    status = store.ReadFile(out byte[] data, handle, offset, chunkSize);
                    if (status == NTStatus.STATUS_END_OF_FILE || data == null || data.Length == 0)
                        break;
                    if (status != NTStatus.STATUS_SUCCESS)
                        throw new IOException($"SMB read failed at offset {offset} for '{loc.RelativePath}': {status}");
                    fs.Write(data, 0, data.Length);
                    offset += data.Length;
                    onProgress?.Invoke(offset, totalBytes);
                }
            }
            finally
            {
                store.CloseFile(handle);
            }
        });
    }

    public static void Upload(SmbLocation loc, SmbConfig cfg, string localPath, CancellationToken ct = default, Action<long, long>? onProgress = null)
    {
        WithShare(loc.Host, loc.Share, cfg, (client, store) =>
        {
            EnsureParentDirs(store, loc.RelativePath);
            string tempRel = loc.RelativePath + ".dvrpart";

            var status = store.CreateFile(
                out object handle,
                out _,
                tempRel,
                AccessMask.GENERIC_WRITE | AccessMask.DELETE | AccessMask.SYNCHRONIZE,
                SMBLibrary.FileAttributes.Normal,
                ShareAccess.None,
                CreateDisposition.FILE_OVERWRITE_IF,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
                null);

            if (status != NTStatus.STATUS_SUCCESS)
                throw new IOException($"SMB create failed for '{tempRel}' on \\\\{loc.Host}\\{loc.Share}: {status}");

            try
            {
                int chunkSize = Math.Min(1024 * 1024, Math.Max(4096, (int)client.MaxWriteSize));
                byte[] buffer = new byte[chunkSize];
                long offset = 0;
                using var fs = File.OpenRead(localPath);
                long totalBytes = fs.Length;
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] payload = read == buffer.Length ? buffer : buffer[..read];
                    status = store.WriteFile(out int written, handle, offset, payload);
                    if (status != NTStatus.STATUS_SUCCESS || written != read)
                        throw new IOException($"SMB write failed at offset {offset} for '{tempRel}': {status}");
                    offset += written;
                    onProgress?.Invoke(offset, totalBytes);
                }

                status = store.SetFileInformation(handle, new FileRenameInformationType2
                {
                    ReplaceIfExists = true,
                    FileName = loc.RelativePath
                });
                if (status != NTStatus.STATUS_SUCCESS)
                    throw new IOException($"SMB rename '{tempRel}' -> '{loc.RelativePath}' failed: {status}");
            }
            finally
            {
                store.CloseFile(handle);
            }
        });
    }

    private static void EnsureParentDirs(ISMBFileStore store, string relPath)
    {
        int lastSep = relPath.LastIndexOf('\\');
        if (lastSep <= 0) return;

        string[] parts = relPath[..lastSep].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string current = "";
        foreach (var part in parts)
        {
            current = string.IsNullOrEmpty(current) ? part : $"{current}\\{part}";
            var status = store.CreateFile(
                out object dirHandle,
                out _,
                current,
                AccessMask.GENERIC_READ,
                SMBLibrary.FileAttributes.Directory,
                ShareAccess.Read | ShareAccess.Write,
                CreateDisposition.FILE_OPEN_IF,
                CreateOptions.FILE_DIRECTORY_FILE,
                null);
            if (status == NTStatus.STATUS_SUCCESS)
                store.CloseFile(dirHandle);
        }
    }

    private static void WithShare(string host, string share, SmbConfig cfg, Action<SMB2Client, ISMBFileStore> action)
    {
        IPAddress ip = IPAddress.TryParse(host, out var parsed)
            ? parsed
            : Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
              ?? Dns.GetHostAddresses(host).First();

        var client = new SMB2Client();
        if (!client.Connect(ip, SMBTransportType.DirectTCPTransport))
            throw new IOException($"Could not connect to SMB server '{host}' ({ip}:445)");

        try
        {
            var loginStatus = client.Login(cfg.Domain, cfg.Username, cfg.Password);
            if (loginStatus != NTStatus.STATUS_SUCCESS)
                throw new IOException($"SMB login failed for '{cfg.Username}' on '{host}': {loginStatus}");

            try
            {
                var store = client.TreeConnect(share, out var treeStatus);
                if (treeStatus != NTStatus.STATUS_SUCCESS)
                    throw new IOException($"SMB tree connect failed for '\\\\{host}\\{share}': {treeStatus}");

                try
                {
                    action(client, store);
                }
                finally
                {
                    store.Disconnect();
                }
            }
            finally
            {
                client.Logoff();
            }
        }
        finally
        {
            client.Disconnect();
        }
    }
}
