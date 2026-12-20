using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MimeKit;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// A small IMAP4rev1 server on 127.0.0.1 for testing the real MailKit client (test double: test
/// project only). It speaks enough of RFC 3501 for MailKit: LOGIN, LIST with SPECIAL-USE, EXAMINE and
/// SELECT, UID SEARCH and UID FETCH, and records every command, so a test can prove the client only
/// examined folders and fetched with BODY.PEEK. It refuses STORE, COPY, MOVE, EXPUNGE and APPEND.
/// </summary>
internal sealed class ScriptedImapServer : IAsyncDisposable
{
    private const string Capabilities = "IMAP4rev1 SPECIAL-USE LITERAL+";

    public sealed record Message(uint Uid, DateTimeOffset InternalDate, byte[] Raw);

    public sealed class Folder(string name, string attributes, uint uidValidity)
    {
        public string Name { get; } = name;
        public string Attributes { get; } = attributes;
        public uint UidValidity { get; } = uidValidity;
        public List<Message> Messages { get; } = [];
        public uint NextUid { get; set; } = 1;
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _sessions = [];
    private Task? _accept;

    public string Username { get; set; } = "projects@example.com";
    public string Password { get; set; } = "app-password-1";
    public List<Folder> Folders { get; } = [new("INBOX", @"\HasNoChildren", 1700000101), new("Sent Items", @"\HasNoChildren \Sent", 1700000102)];

    /// <summary>Every command received, without its tag, in order.</summary>
    public ConcurrentQueue<string> Commands { get; } = new();

    /// <summary>UIDs whose body this server refuses with NO, as for a damaged message.</summary>
    public HashSet<uint> RefusedFetches { get; } = [];

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Folder Inbox => Folders[0];
    public Folder Sent => Folders[1];

    public uint Add(Folder folder, byte[] raw, DateTimeOffset? delivered = null)
    {
        var uid = folder.NextUid++;
        folder.Messages.Add(new Message(uid, delivered ?? SampleMail.BaseDate, raw));
        return uid;
    }

    public static async Task<ScriptedImapServer> StartAsync()
    {
        var server = new ScriptedImapServer();
        server._listener.Start();
        server._accept = server.AcceptAsync();
        await Task.Yield();
        return server;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_sessions) _sessions.Add(ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var reader = new CommandReader(stream);
            Folder? selected = null;
            try
            {
                await WriteAsync(stream, $"* OK [CAPABILITY {Capabilities}] Scripted IMAP ready\r\n");
                while (!_stop.IsCancellationRequested)
                {
                    var line = await reader.ReadCommandAsync(_stop.Token);
                    if (line is null) return;
                    var space = line.IndexOf(' ');
                    if (space < 0) continue;
                    var tag = line[..space];
                    var command = line[(space + 1)..];
                    Commands.Enqueue(command);
                    var words = Tokenize(command);
                    var name = words[0].ToUpperInvariant();
                    if (name == "UID" && words.Count > 1) name = "UID " + words[1].ToUpperInvariant();
                    switch (name)
                    {
                        case "CAPABILITY":
                            await WriteAsync(stream, $"* CAPABILITY {Capabilities}\r\n{tag} OK CAPABILITY completed\r\n");
                            break;
                        case "NOOP":
                            await WriteAsync(stream, $"{tag} OK NOOP completed\r\n");
                            break;
                        case "LOGIN":
                            await WriteAsync(stream, words.Count == 3 && words[1] == Username && words[2] == Password
                                ? $"{tag} OK [CAPABILITY {Capabilities}] Logged in\r\n"
                                : $"{tag} NO [AUTHENTICATIONFAILED] Invalid credentials\r\n");
                            break;
                        case "LIST":
                            await WriteAsync(stream, List(words) + $"{tag} OK LIST completed\r\n");
                            break;
                        case "EXAMINE":
                        case "SELECT":
                            selected = Folders.FirstOrDefault(f => string.Equals(f.Name, words[1], StringComparison.OrdinalIgnoreCase));
                            if (selected is null)
                            {
                                await WriteAsync(stream, $"{tag} NO [NONEXISTENT] No such mailbox\r\n");
                                break;
                            }
                            await WriteAsync(stream, "* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)\r\n"
                                + "* OK [PERMANENTFLAGS ()] Read-only mailbox\r\n"
                                + $"* {selected.Messages.Count} EXISTS\r\n* 0 RECENT\r\n"
                                + $"* OK [UIDVALIDITY {selected.UidValidity}] UIDs valid\r\n"
                                + $"* OK [UIDNEXT {selected.NextUid}] Predicted next UID\r\n"
                                + $"{tag} OK [{(name == "EXAMINE" ? "READ-ONLY" : "READ-WRITE")}] {name} completed\r\n");
                            break;
                        case "UID SEARCH":
                            await WriteAsync(stream, Search(selected, words) + $"{tag} OK SEARCH completed\r\n");
                            break;
                        case "UID FETCH":
                            if (selected is not null && words.Count > 3 && words[3].Contains("BODY", StringComparison.OrdinalIgnoreCase)
                                && selected.Messages.Any(m => RefusedFetches.Contains(m.Uid) && InSet(selected, words[2], m.Uid)))
                            {
                                await WriteAsync(stream, $"{tag} NO [UNAVAILABLE] The message cannot be read\r\n");
                                break;
                            }
                            await FetchAsync(stream, selected, words);
                            await WriteAsync(stream, $"{tag} OK FETCH completed\r\n");
                            break;
                        case "LOGOUT":
                            await WriteAsync(stream, $"* BYE Logging out\r\n{tag} OK LOGOUT completed\r\n");
                            return;
                        default:
                            // STORE, COPY, MOVE, EXPUNGE, APPEND and anything else: refused and recorded.
                            await WriteAsync(stream, $"{tag} NO {name} is not allowed here\r\n");
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // The client went away or the server stopped.
            }
        }
    }

    private string List(List<string> words)
    {
        var specialUseOnly = words.Count > 1 && words[1].Equals("(SPECIAL-USE)", StringComparison.OrdinalIgnoreCase);
        var pattern = words[^1];
        var output = new StringBuilder();
        if (pattern.Length == 0)
            return "* LIST (\\Noselect) \"/\" \"\"\r\n";
        foreach (var folder in Folders)
        {
            if (specialUseOnly && !folder.Attributes.Contains("\\Sent", StringComparison.Ordinal)) continue;
            if (pattern is not ("*" or "%") && !string.Equals(pattern, folder.Name, StringComparison.OrdinalIgnoreCase)) continue;
            output.Append($"* LIST ({folder.Attributes}) \"/\" \"{folder.Name}\"\r\n");
        }
        return output.ToString();
    }

    private static string Search(Folder? folder, List<string> words)
    {
        if (folder is null) return "";
        IEnumerable<Message> found = folder.Messages;
        for (var i = 2; i < words.Count; i++)
        {
            if (words[i].Equals("UID", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count)
            {
                var set = words[++i];
                found = found.Where(m => InSet(folder, set, m.Uid));
            }
            else if (words[i].Equals("SINCE", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count)
            {
                var since = DateTime.ParseExact(words[++i], "d-MMM-yyyy", CultureInfo.InvariantCulture);
                found = found.Where(m => m.InternalDate.UtcDateTime.Date >= since.Date);
            }
        }
        var uids = found.Select(m => m.Uid.ToString(CultureInfo.InvariantCulture)).ToList();
        return "* SEARCH" + (uids.Count > 0 ? " " + string.Join(' ', uids) : "") + "\r\n";
    }

    private static async Task FetchAsync(NetworkStream stream, Folder? folder, List<string> words)
    {
        if (folder is null || words.Count < 4) return;
        var items = string.Join(' ', words.Skip(3)).Trim('(', ')').ToUpperInvariant();
        for (var index = 0; index < folder.Messages.Count; index++)
        {
            var message = folder.Messages[index];
            if (!InSet(folder, words[2], message.Uid)) continue;
            var parts = new List<string> { $"UID {message.Uid}" };
            if (items.Contains("INTERNALDATE", StringComparison.Ordinal))
                parts.Add($"INTERNALDATE \"{message.InternalDate.ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture)} +0000\"");
            if (items.Contains("ENVELOPE", StringComparison.Ordinal))
                parts.Add($"ENVELOPE {Envelope(message.Raw)}");
            var head = $"* {index + 1} FETCH ({string.Join(' ', parts)}";
            if (items.Contains("BODY.PEEK[]", StringComparison.Ordinal) || items.Contains("BODY[]", StringComparison.Ordinal))
            {
                await WriteAsync(stream, head + $" BODY[] {{{message.Raw.Length}}}\r\n");
                await stream.WriteAsync(message.Raw);
                await WriteAsync(stream, ")\r\n");
            }
            else
            {
                await WriteAsync(stream, head + ")\r\n");
            }
        }
    }

    /// <summary>An ENVELOPE with the date, subject and Message-ID; the address lists are NIL, which the client allows.</summary>
    private static string Envelope(byte[] raw)
    {
        using var input = new MemoryStream(raw);
        var message = MimeMessage.Load(input);
        static string Quote(string? value) => value is null ? "NIL" : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        return $"({Quote(message.Date.ToString("r", CultureInfo.InvariantCulture))} {Quote(message.Subject)} NIL NIL NIL NIL NIL NIL NIL "
            + $"{Quote(message.MessageId is null ? null : "<" + message.MessageId + ">")})";
    }

    /// <summary>A UID set such as <c>1:*</c>, <c>4,7</c> or <c>3:4294967295</c>; <c>*</c> is the highest UID in use (RFC 3501, 6.4.8).</summary>
    private static bool InSet(Folder folder, string set, uint uid)
    {
        var highest = folder.Messages.Count == 0 ? 0u : folder.Messages.Max(m => m.Uid);
        uint Value(string text) => text == "*" ? highest : uint.Parse(text, CultureInfo.InvariantCulture);
        foreach (var part in set.Split(','))
        {
            var bounds = part.Split(':');
            var low = Value(bounds[0]);
            var high = bounds.Length > 1 ? Value(bounds[1]) : low;
            if (low > high) (low, high) = (high, low);
            if (uid >= low && uid <= high) return true;
        }
        return false;
    }

    /// <summary>Splits a command into words: atoms, quoted strings (unquoted), and parenthesized groups kept whole.</summary>
    private static List<string> Tokenize(string command)
    {
        var words = new List<string>();
        var i = 0;
        while (i < command.Length)
        {
            if (command[i] == ' ')
            {
                i++;
                continue;
            }
            if (command[i] == '"')
            {
                var value = new StringBuilder();
                for (i++; i < command.Length && command[i] != '"'; i++)
                {
                    if (command[i] == '\\' && i + 1 < command.Length) i++;
                    value.Append(command[i]);
                }
                i++;
                words.Add(value.ToString());
                continue;
            }
            if (command[i] == '(')
            {
                var depth = 0;
                var start = i;
                for (; i < command.Length; i++)
                {
                    if (command[i] == '(') depth++;
                    else if (command[i] == ')' && --depth == 0) break;
                }
                words.Add(command[start..Math.Min(i + 1, command.Length)]);
                i++;
                continue;
            }
            var end = command.IndexOf(' ', i);
            if (end < 0) end = command.Length;
            words.Add(command[i..end]);
            i = end;
        }
        return words;
    }

    private static Task WriteAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        if (_accept is not null) await _accept;
        Task[] sessions;
        lock (_sessions) sessions = [.. _sessions];
        await Task.WhenAll(sessions);
        _stop.Dispose();
    }

    /// <summary>Reads one command line, folding in any literal ({n} or {n+}) as a quoted string.</summary>
    private sealed class CommandReader(NetworkStream stream)
    {
        private readonly byte[] _one = new byte[1];

        public async Task<string?> ReadCommandAsync(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (true)
            {
                var part = await ReadLineAsync(ct);
                if (part is null) return null;
                var match = System.Text.RegularExpressions.Regex.Match(part, @"\{(\d+)(\+?)\}$");
                if (!match.Success)
                {
                    line.Append(part);
                    return line.ToString();
                }
                line.Append(part[..match.Index]);
                if (match.Groups[2].Value.Length == 0)
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("+ Ready for literal\r\n"), ct);
                var literal = new byte[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)];
                await stream.ReadExactlyAsync(literal, ct);
                line.Append('"').Append(Encoding.UTF8.GetString(literal).Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            }
        }

        private async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var bytes = new List<byte>();
            while (true)
            {
                if (await stream.ReadAsync(_one, ct) == 0) return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
                if (_one[0] == '\n')
                {
                    if (bytes.Count > 0 && bytes[^1] == '\r') bytes.RemoveAt(bytes.Count - 1);
                    return Encoding.UTF8.GetString([.. bytes]);
                }
                bytes.Add(_one[0]);
            }
        }
    }
}
