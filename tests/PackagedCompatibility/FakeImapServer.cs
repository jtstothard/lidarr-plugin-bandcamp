#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Minimal scripted IMAP4rev1 server on loopback, shared by the unit tests and the packaged
// compatibility harness (which has no MailKit or plugin references of its own). It serves
// synthetic messages over TLS and records every command, so tests can prove the client only
// ever reads: EXAMINE, never SELECT; BODY.PEEK, never BODY[]; no STORE/COPY/MOVE/EXPUNGE/CLOSE.
// It implements only what a read-only MailKit client sends; anything else gets BAD.
public sealed class FakeImapServer : IDisposable
{
    public const string User = "reader@example.test";
    public const string Pass = "fixture-app-password";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly bool _startTls;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _commands = new();

    public FakeImapServer(bool startTls = false)
    {
        _certificate = CreateCertificate();
        _startTls = startTls;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public uint UidValidity { get; set; } = 7;

    public Dictionary<string, List<FakeImapMessage>> Folders { get; } = new(StringComparer.Ordinal)
    {
        ["INBOX"] = new List<FakeImapMessage>()
    };

    public List<FakeImapMessage> Inbox => Folders["INBOX"];

    /// <summary>
    /// SPECIAL-USE attributes by folder name (for example "[Google Mail]/All Mail" → "\\All"). When
    /// any are set the server advertises SPECIAL-USE, as Gmail does.
    /// </summary>
    public Dictionary<string, string> SpecialUse { get; } = new(StringComparer.Ordinal);

    /// <summary>Accepts the FLAGGED search key but ignores it, like a server whose search is wrong.</summary>
    public bool IgnoreFlaggedSearch { get; set; }

    /// <summary>Every command line received (LOGIN arguments replaced), in order.</summary>
    public IReadOnlyList<string> Commands => _commands.ToArray();

    /// <summary>Command names (with UID prefix kept), e.g. "LOGIN", "EXAMINE", "UID FETCH".</summary>
    public IReadOnlyList<string> CommandNames => Commands.Select(NameOf).ToArray();

    public int Connections;

    /// <summary>Accepts the fixture's self-signed certificate and nothing else.</summary>
    public bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate != null && certificate.GetCertHashString() == _certificate.GetCertHashString();

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate.Dispose();
    }

    private static string NameOf(string command)
    {
        var parts = command.Split(' ', 4);
        if (parts.Length < 2) return string.Empty;
        var name = parts[1].ToUpperInvariant();
        return name == "UID" && parts.Length > 2 ? "UID " + parts[2].ToUpperInvariant() : name;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
            catch { return; }
            Interlocked.Increment(ref Connections);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        Stream stream = client.GetStream();
        try
        {
            if (!_startTls)
            {
                stream = await SecureAsync(stream).ConfigureAwait(false);
            }

            var session = new Session(this, stream);
            await session.WriteAsync("* OK [CAPABILITY " + Capabilities(_startTls && stream is not SslStream) + "] Fake IMAP ready").ConfigureAwait(false);
            await session.RunAsync().ConfigureAwait(false);
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (IOException) { }
        catch (System.Security.Authentication.AuthenticationException) { }
        finally
        {
            stream.Dispose();
        }
    }

    private string Capabilities(bool beforeTls) =>
        beforeTls ? "IMAP4rev1 STARTTLS LOGINDISABLED" : "IMAP4rev1" + (SpecialUse.Count > 0 ? " SPECIAL-USE" : string.Empty);

    private async Task<Stream> SecureAsync(Stream stream)
    {
        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsServerAsync(_certificate).ConfigureAwait(false);
        return ssl;
    }

    public static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Round-trip through PKCS#12 so SslStream can use the private key on every platform.
#pragma warning disable SYSLIB0057
        return new X509Certificate2(ephemeral.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
#pragma warning restore SYSLIB0057
    }

    private sealed class Session
    {
        private readonly FakeImapServer _server;
        private Stream _stream;
        private bool _authenticated;
        private string? _folder;

        public Session(FakeImapServer server, Stream stream)
        {
            _server = server;
            _stream = stream;
        }

        public async Task WriteAsync(string line)
        {
            var bytes = Encoding.ASCII.GetBytes(line + "\r\n");
            await _stream.WriteAsync(bytes).ConfigureAwait(false);
            await _stream.FlushAsync().ConfigureAwait(false);
        }

        private async Task WriteRawAsync(byte[] bytes)
        {
            await _stream.WriteAsync(bytes).ConfigureAwait(false);
        }

        private async Task<string?> ReadLineAsync()
        {
            var buffer = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                var read = await _stream.ReadAsync(one).ConfigureAwait(false);
                if (read == 0) return buffer.Count == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
                if (one[0] == '\n')
                {
                    if (buffer.Count > 0 && buffer[^1] == '\r') buffer.RemoveAt(buffer.Count - 1);
                    return Encoding.UTF8.GetString(buffer.ToArray());
                }
                buffer.Add(one[0]);
            }
        }

        // Reads one command, following synchronizing literals ({n}) with a continuation.
        private async Task<(string Line, List<string> Literals)?> ReadCommandAsync()
        {
            var text = new StringBuilder();
            var literals = new List<string>();
            while (true)
            {
                var line = await ReadLineAsync().ConfigureAwait(false);
                if (line == null) return null;
                var open = line.LastIndexOf('{');
                if (line.EndsWith('}') && open >= 0 && int.TryParse(line[(open + 1)..^1].TrimEnd('+'), out var length))
                {
                    if (!line.EndsWith("+}", StringComparison.Ordinal)) await WriteAsync("+ Ready").ConfigureAwait(false);
                    var data = new byte[length];
                    var total = 0;
                    while (total < length)
                    {
                        var read = await _stream.ReadAsync(data.AsMemory(total)).ConfigureAwait(false);
                        if (read == 0) return null;
                        total += read;
                    }
                    literals.Add(Encoding.UTF8.GetString(data));
                    text.Append(line[..open]).Append("\u0001");
                    continue;
                }

                text.Append(line);
                return (text.ToString(), literals);
            }
        }

        public async Task RunAsync()
        {
            while (true)
            {
                var command = await ReadCommandAsync().ConfigureAwait(false);
                if (command == null) return;
                var tokens = Tokenize(command.Value.Line, command.Value.Literals);
                if (tokens.Count < 2)
                {
                    await WriteAsync("* BAD empty command").ConfigureAwait(false);
                    continue;
                }

                var tag = tokens[0];
                var name = tokens[1].ToUpperInvariant();
                var args = tokens.Skip(2).ToList();
                var uid = false;
                if (name == "UID" && args.Count > 0)
                {
                    uid = true;
                    name = args[0].ToUpperInvariant();
                    args = args.Skip(1).ToList();
                }

                _server._commands.Enqueue(name == "LOGIN" ? tag + " LOGIN <redacted>" : command.Value.Line.Replace("\u0001", "{literal}"));

                switch (name)
                {
                    case "CAPABILITY":
                        await WriteAsync("* CAPABILITY " + _server.Capabilities(_server._startTls && _stream is not SslStream)).ConfigureAwait(false);
                        await WriteAsync(tag + " OK CAPABILITY completed").ConfigureAwait(false);
                        break;
                    case "NOOP":
                        await WriteAsync(tag + " OK NOOP completed").ConfigureAwait(false);
                        break;
                    case "STARTTLS" when _server._startTls && _stream is not SslStream:
                        await WriteAsync(tag + " OK Begin TLS negotiation now").ConfigureAwait(false);
                        _stream = await _server.SecureAsync(_stream).ConfigureAwait(false);
                        break;
                    case "LOGIN":
                        if (_server._startTls && _stream is not SslStream)
                        {
                            await WriteAsync(tag + " NO LOGIN is disabled before STARTTLS").ConfigureAwait(false);
                        }
                        else if (args.Count == 2 && args[0] == User && args[1] == Pass)
                        {
                            _authenticated = true;
                            await WriteAsync(tag + " OK [CAPABILITY " + _server.Capabilities(false) + "] Logged in").ConfigureAwait(false);
                        }
                        else
                        {
                            await WriteAsync(tag + " NO [AUTHENTICATIONFAILED] Invalid credentials").ConfigureAwait(false);
                        }
                        break;
                    case "LIST" when _authenticated && args.Count >= 2:
                        // LIST "" pattern, LIST (SPECIAL-USE) "" pattern, or LIST "" pattern RETURN (SPECIAL-USE).
                        var listArgs = args.Where(a => !a.StartsWith('(') && !a.Equals("RETURN", StringComparison.OrdinalIgnoreCase)).ToList();
                        var specialOnly = args.Count > 0 && args[0].Equals("(SPECIAL-USE)", StringComparison.OrdinalIgnoreCase);
                        await ListAsync(listArgs.Count >= 2 ? listArgs[1] : string.Empty, specialOnly).ConfigureAwait(false);
                        await WriteAsync(tag + " OK LIST completed").ConfigureAwait(false);
                        break;
                    case "EXAMINE" when _authenticated && args.Count >= 1:
                    case "SELECT" when _authenticated && args.Count >= 1:
                        var folder = args[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : args[0];
                        if (!_server.Folders.TryGetValue(folder, out var messages))
                        {
                            await WriteAsync(tag + " NO [NONEXISTENT] No such mailbox").ConfigureAwait(false);
                            break;
                        }
                        _folder = folder;
                        await WriteAsync("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)").ConfigureAwait(false);
                        await WriteAsync($"* {messages.Count} EXISTS").ConfigureAwait(false);
                        await WriteAsync("* 0 RECENT").ConfigureAwait(false);
                        await WriteAsync($"* OK [UIDVALIDITY {_server.UidValidity}] UIDs valid").ConfigureAwait(false);
                        await WriteAsync($"* OK [UIDNEXT {(messages.Count == 0 ? 1 : messages.Max(m => m.Uid) + 1)}] Predicted next UID").ConfigureAwait(false);
                        if (name == "EXAMINE")
                        {
                            await WriteAsync("* OK [PERMANENTFLAGS ()] No permanent flags permitted").ConfigureAwait(false);
                            await WriteAsync(tag + " OK [READ-ONLY] EXAMINE completed").ConfigureAwait(false);
                        }
                        else
                        {
                            await WriteAsync("* OK [PERMANENTFLAGS (\\Seen \\Deleted \\*)] Flags permitted").ConfigureAwait(false);
                            await WriteAsync(tag + " OK [READ-WRITE] SELECT completed").ConfigureAwait(false);
                        }
                        break;
                    case "SEARCH" when _folder != null:
                        var matches = Search(_server.Folders[_folder], args);
                        await WriteAsync("* SEARCH" + string.Concat(matches.Select(m => " " + (uid ? m.Uid : Sequence(m))))).ConfigureAwait(false);
                        await WriteAsync(tag + " OK SEARCH completed").ConfigureAwait(false);
                        break;
                    case "FETCH" when _folder != null && args.Count >= 2:
                        await FetchAsync(uid, args[0], string.Join(" ", args.Skip(1))).ConfigureAwait(false);
                        await WriteAsync(tag + " OK FETCH completed").ConfigureAwait(false);
                        break;
                    case "LOGOUT":
                        await WriteAsync("* BYE Logging out").ConfigureAwait(false);
                        await WriteAsync(tag + " OK LOGOUT completed").ConfigureAwait(false);
                        return;
                    default:
                        // STORE, COPY, MOVE, EXPUNGE, CLOSE, APPEND, DELETE … are recorded above and refused.
                        await WriteAsync(tag + " BAD Not supported by the fake server").ConfigureAwait(false);
                        break;
                }
            }
        }

        private async Task ListAsync(string pattern, bool specialOnly = false)
        {
            if (pattern.Length == 0)
            {
                await WriteAsync("* LIST (\\Noselect) \"/\" \"\"").ConfigureAwait(false);
                return;
            }

            foreach (var folder in _server.Folders.Keys)
            {
                var special = _server.SpecialUse.TryGetValue(folder, out var attribute) ? " " + attribute : string.Empty;
                if (specialOnly && special.Length == 0)
                {
                    continue;
                }

                if (string.Equals(folder, pattern, StringComparison.Ordinal) ||
                    (folder == "INBOX" && pattern.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) ||
                    pattern is "*" or "%")
                {
                    await WriteAsync($"* LIST (\\HasNoChildren{special}) \"/\" \"{folder}\"").ConfigureAwait(false);
                }
            }
        }

        private int Sequence(FakeImapMessage message) => _server.Folders[_folder!].IndexOf(message) + 1;

        private List<FakeImapMessage> Search(List<FakeImapMessage> messages, List<string> args)
        {
            IEnumerable<FakeImapMessage> result = messages;
            for (var i = 0; i < args.Count; i++)
            {
                var key = args[i].ToUpperInvariant();
                var value = i + 1 < args.Count ? args[i + 1] : string.Empty;
                switch (key)
                {
                    case "CHARSET":
                        i++;
                        break;
                    case "SINCE":
                        var since = DateTime.ParseExact(value, new[] { "d-MMM-yyyy", "dd-MMM-yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                        result = result.Where(m => m.InternalDate.Date >= since.Date);
                        i++;
                        break;
                    case "FROM":
                        result = result.Where(m => m.Header("From").Contains(value, StringComparison.OrdinalIgnoreCase));
                        i++;
                        break;
                    case "SUBJECT":
                        result = result.Where(m => m.Header("Subject").Contains(value, StringComparison.OrdinalIgnoreCase));
                        i++;
                        break;
                    case "ALL":
                        break;
                    case "FLAGGED":
                        if (!_server.IgnoreFlaggedSearch)
                        {
                            result = result.Where(m => m.Flags.Contains("\\Flagged"));
                        }

                        break;
                    default:
                        throw new InvalidOperationException("Unsupported search key in fake server: " + key);
                }
            }

            return result.ToList();
        }

        private async Task FetchAsync(bool uid, string set, string items)
        {
            var messages = _server.Folders[_folder!];
            var selected = messages.Where(m => InSet(set, uid ? m.Uid : (uint)Sequence(m), uid ? messages.Max(x => x.Uid) : (uint)messages.Count)).ToList();
            var upper = items.ToUpperInvariant();
            foreach (var message in selected)
            {
                var parts = new List<string>();
                if (uid || upper.Contains("UID")) parts.Add("UID " + message.Uid);
                if (upper.Contains("FLAGS")) parts.Add("FLAGS (" + string.Join(" ", message.Flags) + ")");
                if (upper.Contains("INTERNALDATE")) parts.Add("INTERNALDATE \"" + message.InternalDate.ToString("dd-MMM-yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture) + "\"");
                if (upper.Contains("RFC822.SIZE")) parts.Add("RFC822.SIZE " + message.Raw.Length);

                var body = upper.Contains("BODY.PEEK[]") || upper.Contains("BODY[]");
                var headerFields = System.Text.RegularExpressions.Regex.Match(upper, @"BODY(?<peek>\.PEEK)?\[HEADER\.FIELDS \((?<names>[^)]*)\)\]");
                if ((upper.Contains("BODY[]") && !upper.Contains("BODY.PEEK[]")) ||
                    (headerFields.Success && !headerFields.Groups["peek"].Success))
                {
                    // A non-peek body fetch sets \Seen on a real server.
                    message.Flags.Add("\\Seen");
                }

                var prefix = $"* {Sequence(message)} FETCH (" + string.Join(" ", parts);
                if (headerFields.Success)
                {
                    var names = headerFields.Groups["names"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var headers = Encoding.UTF8.GetBytes(message.Headers(names) + "\r\n");
                    await WriteRawAsync(Encoding.ASCII.GetBytes(prefix + (parts.Count > 0 ? " " : string.Empty) +
                        $"BODY[HEADER.FIELDS ({string.Join(" ", names)})] {{{headers.Length}}}\r\n")).ConfigureAwait(false);
                    await WriteRawAsync(headers).ConfigureAwait(false);
                    await WriteAsync(")").ConfigureAwait(false);
                }
                else if (body)
                {
                    await WriteRawAsync(Encoding.ASCII.GetBytes(prefix + (parts.Count > 0 ? " " : string.Empty) + $"BODY[] {{{message.Raw.Length}}}\r\n")).ConfigureAwait(false);
                    await WriteRawAsync(message.Raw).ConfigureAwait(false);
                    await WriteAsync(")").ConfigureAwait(false);
                }
                else
                {
                    await WriteAsync(prefix + ")").ConfigureAwait(false);
                }
            }
        }

        private static bool InSet(string set, uint value, uint max)
        {
            foreach (var range in set.Split(','))
            {
                var ends = range.Split(':');
                uint Parse(string s) => s == "*" ? max : uint.Parse(s, CultureInfo.InvariantCulture);
                var low = Parse(ends[0]);
                var high = ends.Length > 1 ? Parse(ends[1]) : low;
                if (low > high) (low, high) = (high, low);
                if (value >= low && value <= high) return true;
            }

            return false;
        }

        private static List<string> Tokenize(string line, List<string> literals)
        {
            var tokens = new List<string>();
            var literal = 0;
            var i = 0;
            while (i < line.Length)
            {
                var c = line[i];
                if (c == ' ') { i++; continue; }
                if (c == '\u0001') { tokens.Add(literals[literal++]); i++; continue; }
                if (c == '"')
                {
                    var value = new StringBuilder();
                    i++;
                    while (i < line.Length && line[i] != '"')
                    {
                        if (line[i] == '\\' && i + 1 < line.Length) i++;
                        value.Append(line[i++]);
                    }
                    i++;
                    tokens.Add(value.ToString());
                    continue;
                }
                if (c == '(')
                {
                    // Keep parenthesized lists (FETCH items) as one token.
                    var depth = 0;
                    var start = i;
                    do
                    {
                        if (line[i] == '(') depth++;
                        else if (line[i] == ')') depth--;
                        i++;
                    } while (i < line.Length && depth > 0);
                    tokens.Add(line[start..i]);
                    continue;
                }
                var end = i;
                var brackets = 0;
                while (end < line.Length && (line[end] != ' ' || brackets > 0))
                {
                    if (line[end] == '[') brackets++;
                    else if (line[end] == ']') brackets--;
                    end++;
                }
                tokens.Add(line[i..end]);
                i = end;
            }

            return tokens;
        }
    }
}

public sealed class FakeImapMessage
{
    public FakeImapMessage(uint uid, DateTime internalDate, string raw)
    {
        Uid = uid;
        InternalDate = internalDate;
        Raw = Encoding.UTF8.GetBytes(raw.Replace("\r\n", "\n").Replace("\n", "\r\n"));
    }

    public uint Uid { get; }
    public DateTime InternalDate { get; }
    public byte[] Raw { get; }
    public HashSet<string> Flags { get; } = new();

    /// <summary>The raw header lines (with folded continuations) whose names are listed, in message order.</summary>
    public string Headers(IEnumerable<string> names)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var text = new StringBuilder();
        var keep = false;
        foreach (var line in Encoding.UTF8.GetString(Raw).Split("\r\n"))
        {
            if (line.Length == 0) break;
            if (line[0] is ' ' or '\t')
            {
                if (keep) text.Append(line).Append("\r\n");
                continue;
            }

            var colon = line.IndexOf(':');
            keep = colon > 0 && wanted.Contains(line[..colon]);
            if (keep) text.Append(line).Append("\r\n");
        }

        return text.ToString();
    }

    public string Header(string name)
    {
        foreach (var line in Encoding.UTF8.GetString(Raw).Split("\r\n"))
        {
            if (line.Length == 0) break;
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) return line[(name.Length + 1)..].Trim();
        }

        return string.Empty;
    }

    /// <summary>
    /// A synthetic Bandcamp "Your download from …" email in the shape observed in real ones
    /// (multipart/alternative, text and HTML parts, the plain-text sentence wrapped before the link).
    /// All identifiers are made up.
    /// </summary>
    public static FakeImapMessage BandcampDownload(uint uid, DateTime date, string sender, string title, string link,
        string fromAddress = "noreply@bandcamp.com", string? subject = null, bool textPart = true, string? fromHeader = null,
        int paddingBytes = 0)
    {
        var htmlLink = link.Replace("&", "&amp;");
        var text = textPart
            ? $"""

               --b1
               Content-Type: text/plain; charset=us-ascii
               Content-Transfer-Encoding: 7bit

               Hi,

               To start your free download of "{title}," please click
               the following link:

               {link}

               Thanks,
               Bandcamp
               """
            : string.Empty;
        var raw = $"""
                   From: {fromHeader ?? sender + " <" + fromAddress + ">"}
                   Reply-To: {sender} <{fromAddress}>
                   To: Fan <fan@example.test>
                   Subject: {subject ?? "Your download from " + sender}
                   Date: {date.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture)}
                   Message-ID: <fixture-{uid}@example.test>
                   MIME-Version: 1.0
                   Content-Type: multipart/alternative; boundary="b1"
                   {text}

                   --b1
                   Content-Type: text/html; charset=us-ascii
                   Content-Transfer-Encoding: 7bit

                   <html><body><p>To start your free download of "{title}," please click the following link:</p>
                   <p><a href="{htmlLink}">{htmlLink}</a><br></p></body></html>
                   {(paddingBytes > 0 ? "<!--" + new string('x', paddingBytes) + "-->" : string.Empty)}
                   --b1--

                   """;
        return new FakeImapMessage(uid, date, raw);
    }
}
