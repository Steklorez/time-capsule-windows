using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace TimeCapsuleDrive.Install;

/// <summary>
/// Gets the setup file of a newer version, on the user's click in the setup window. That window runs as
/// administrator and what is fetched here will run as administrator, so: one fixed repository, HTTPS (TLS 1.2
/// or newer) with a certificate the computer itself trusts, known host names only, a folder only
/// administrators can write to, and the file is run only if its SHA-256 is the one GitHub's release list gives,
/// while a handle that keeps others from writing to it is held from the check to the start.
/// </summary>
static class Releases
{
    const string Repository = "Steklorez/time-capsule-windows";
    const string Asset = "TimeCapsuleDriveSetup.exe";
    const string Prefix = "TimeCapsuleDriveSetup-";
    const long Largest = 200L << 20;
    static readonly string[] Hosts = { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };

    // For tests, which set them by reflection inside their own process; nothing outside the program can.
    internal static Func<HttpMessageHandler>? TestHandler = null;
    internal static string? TestFolder = null;
    internal static Action<ProcessStartInfo>? TestRun = null;
    internal static int StallMs = 30_000;

    static string Folder => TestFolder ?? Path.Combine(Installer.InstallDir, "download");

    /// <summary>True when this process may write to the download folder.</summary>
    public static bool Allowed => TestFolder != null || Installer.IsElevated();

    /// <summary>The file GitHub gave is not one that may be run; the user is sent to the download page instead.</summary>
    public sealed class Rejected : Exception
    {
        public Rejected(string why) : base(why) { }
    }

    /// <summary>A client that does not follow redirects by itself and trusts only the computer's certificates.</summary>
    public static HttpClient Client(TimeSpan timeout)
    {
        var handler = TestHandler?.Invoke() ?? Handler();
        var http = new HttpClient(handler) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TimeCapsuleDrive/" + Installer.Version);
        return http;
    }

    static HttpClientHandler Handler()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
#if NETFRAMEWORK
        // Windows 7 does not offer TLS 1.2 unless asked; TLS 1.3 exists from Windows 11 on.
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12
            | (Environment.OSVersion.Version.Build >= 20348 ? (SecurityProtocolType)12288 : 0);
#else
        handler.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
#endif
        // A certificate added by the user alone (and a proxy of the user's own to present it) must not count.
        handler.ServerCertificateCustomValidationCallback = (_, certificate, sent, errors) =>
        {
            if (errors != SslPolicyErrors.None || certificate == null) return false;
            using var chain = new X509Chain(true); // machine context
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (sent != null)
                foreach (var e in sent.ChainElements) chain.ChainPolicy.ExtraStore.Add(e.Certificate);
            return chain.Build(certificate);
        };
        return handler;
    }

    /// <summary>A downloaded and verified setup file. Dispose releases the hold on it.</summary>
    public sealed class Verified : IDisposable
    {
        readonly FileStream _hold;
        internal Verified(FileStream hold) => _hold = hold;
        public string File => _hold.Name;

        /// <summary>Opens the new version's window; it inherits the administrator rights of this one.</summary>
        public void Run(string takenLetters)
        {
            var psi = new ProcessStartInfo(File, "setup --taken " + takenLetters) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(File)! };
            if (TestRun != null) TestRun(psi);
            else using (Process.Start(psi)) { }
        }

        public void Dispose() => _hold.Dispose();
    }

    /// <summary>Removes downloads made earlier; one that is running now stays for next time.</summary>
    public static void CleanUp()
    {
        try
        {
            foreach (var file in Directory.GetFiles(Folder, Prefix + "*.exe"))
                try { System.IO.File.Delete(file); } catch (Exception) { }
        }
        catch (Exception) { }
    }

    /// <param name="progress">Bytes received and bytes expected.</param>
    public static async Task<Verified> DownloadAsync(Version version, Action<long, long> progress, CancellationToken cancel)
    {
        using var http = Client(Timeout.InfiniteTimeSpan);
        // A server that goes silent ends the attempt; every piece received starts the clock again.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(StallMs);
        try
        {
            // The version has been parsed as one, so nothing but digits and dots goes into these addresses.
            var (digest, size) = await AssetAsync(http, version, stall.Token);
            var address = new Uri($"https://github.com/{Repository}/releases/download/v{version}/{Asset}");
            using var reply = await GetAsync(http, address, stall.Token);

            Directory.CreateDirectory(Folder);
            CleanUp();
            string file = Path.Combine(Folder, Prefix + Guid.NewGuid().ToString("N") + ".exe");
            bool keep = false;
            try
            {
                long total = reply.Content.Headers.ContentLength ?? size, got = 0;
                using (var to = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var from = await reply.Content.ReadAsStreamAsync())
                // Reading from the network does not watch the token on .NET Framework; closing the reply ends it.
                using (stall.Token.Register(() => reply.Dispose()))
                {
                    var buffer = new byte[64 * 1024];
                    int n;
                    while ((n = await from.ReadAsync(buffer, 0, buffer.Length, stall.Token)) > 0)
                    {
                        stall.CancelAfter(StallMs);
                        if ((got += n) > Largest) throw new Rejected("too large");
                        await to.WriteAsync(buffer, 0, n, stall.Token);
                        progress(got, total);
                    }
                }
                if (total > 0 && got != total) throw new IOException(T.UpdateCut);

                // From here until the file has been started nobody can change it.
                var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    using var sha = SHA256.Create();
                    string actual = BitConverter.ToString(sha.ComputeHash(hold)).Replace("-", "");
                    if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase)) throw new Rejected("SHA-256 mismatch");
                    cancel.ThrowIfCancellationRequested();
                    keep = true;
                    return new Verified(hold);
                }
                finally { if (!keep) hold.Dispose(); }
            }
            finally
            {
                if (!keep) try { System.IO.File.Delete(file); } catch (Exception) { }
            }
        }
        catch (Exception) when (cancel.IsCancellationRequested) { throw new OperationCanceledException(cancel); }
        catch (Exception e) when (stall.IsCancellationRequested && e is not Rejected) { throw new IOException(T.UpdateCut, e); }
    }

    /// <summary>SHA-256 (hex) and size GitHub gives for the setup file of this version.</summary>
    static async Task<(string digest, long size)> AssetAsync(HttpClient http, Version version, CancellationToken cancel)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/tags/v{version}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var reply = await http.SendAsync(request, cancel);
        reply.EnsureSuccessStatusCode();
        byte[] json = await reply.Content.ReadAsByteArrayAsync();
        using var reader = JsonReaderWriterFactory.CreateJsonReader(json, XmlDictionaryReaderQuotas.Max);
        var asset = XElement.Load(reader).Element("assets")?.Elements().FirstOrDefault(a => (string?)a.Element("name") == Asset);
        var m = Regex.Match((string?)asset?.Element("digest") ?? "", "^sha256:([0-9a-fA-F]{64})$");
        if (!m.Success) throw new Rejected("GitHub gives no SHA-256 for the file");
        long.TryParse((string?)asset!.Element("size"), out long size);
        return (m.Groups[1].Value, size);
    }

    static async Task<HttpResponseMessage> GetAsync(HttpClient http, Uri address, CancellationToken cancel)
    {
        for (int i = 0; i < 5; i++)
        {
            if (address.Scheme != Uri.UriSchemeHttps || !Hosts.Contains(address.Host, StringComparer.OrdinalIgnoreCase))
                throw new Rejected("unexpected address: " + address.Scheme + "://" + address.Host);
            var reply = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, address), HttpCompletionOption.ResponseHeadersRead, cancel);
            if ((int)reply.StatusCode is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } next)
            {
                address = new Uri(address, next);
                reply.Dispose();
                continue;
            }
            reply.EnsureSuccessStatusCode();
            return reply;
        }
        throw new Rejected("too many redirects");
    }
}
