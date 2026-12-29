using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace Chalk.Tds.Tests;

/// <summary>What a server answered a request with, token by token, as far as these tests read them.</summary>
internal sealed class RawResponse
{
    public List<(int Number, string Message)> Errors { get; } = [];

    public List<string> Columns { get; } = [];

    public List<object?[]> Rows { get; } = [];

    /// <summary>Each done token's status bits and row count, in order.</summary>
    public List<(ushort Status, long Rows)> Done { get; } = [];

    public bool LoggedIn { get; set; }

    /// <summary>The kind of each environment change the server announced: 18 acknowledges a reset.</summary>
    public List<byte> EnvironmentChanges { get; } = [];

    /// <summary>The integers a procedure call handed back: a prepared statement's handle.</summary>
    public List<int> Returned { get; } = [];
}

/// <summary>
/// A client that builds its own messages and reads the server's tokens itself: for what Microsoft's client
/// cannot be made to send, and for driving the protocol over a stream in memory, where no port is opened.
/// It reads columns of the few types these tests select: integers, bits and text.
/// </summary>
internal sealed class RawClient : IAsyncDisposable
{
    private readonly IDisposable _connection;
    private readonly TcpClient? _tcp;
    private readonly TdsTransport _transport;

    private RawClient(IDisposable connection, TdsTransport transport)
    {
        _connection = connection;
        _tcp = connection as TcpClient;
        _transport = transport;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Connects to a listening host over TCP, as TDS 7.4 does.</summary>
    public static async Task<RawClient> ConnectAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
        return await OverAsync(tcp.GetStream(), tcp);
    }

    /// <summary>
    /// Opens a connection over <paramref name="stream"/> as TDS 7.4 does: the pre-login exchange, then TLS
    /// with its handshake inside TDS packets. With <paramref name="encryption"/> set to what a client that
    /// cannot encrypt sends, it stops after the server's answer.
    /// </summary>
    public static async Task<RawClient> OverAsync(Stream stream, IDisposable? owner = null, byte encryption = PreLogin.EncryptOn)
    {
        var transport = new TdsTransport(stream);
        var client = new RawClient(owner ?? stream, transport);
        await transport.WriteMessageAsync(TdsMessageType.PreLogin, PreLoginMessage(encryption), Ct);
        var reply = await transport.ReadMessageAsync(Ct);
        Assert.NotNull(reply);
        client.ServerEncryption = PreLogin.Parse(reply.Payload).Encryption;
        if (encryption == PreLogin.EncryptNotSupported)
        {
            return client;
        }

        var handshake = new TdsHandshakeStream(stream);
        var tls = new SslStream(handshake, leaveInnerStreamOpen: false);
        await tls.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls12,
                // The certificate is made for the run and signed by nobody.
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
            Ct);
        handshake.Complete();
        transport.Stream = tls;
        return client;
    }

    /// <summary>A transport over <paramref name="stream"/> with nothing sent: for a client that breaks the protocol's opening.</summary>
    public static RawClient Bare(Stream stream) => new(stream, new TdsTransport(stream));

    /// <summary>The encryption option of the server's pre-login answer.</summary>
    public byte ServerEncryption { get; private set; }

    public TdsTransport Transport => _transport;

    /// <summary>Sends a login record and returns the error the server answers with: its number and message.</summary>
    public async Task<(int Number, string Message)> LoginRefusedAsync(bool integrated = false, bool federated = false, string? password = null)
    {
        await _transport.WriteMessageAsync(TdsMessageType.Login, Login(integrated, federated, password), Ct);
        var response = await ReadAsync();
        Assert.False(response.LoggedIn);
        return Assert.Single(response.Errors);
    }

    /// <summary>Logs in with the user name and the key, or a key of the test's own, and expects to be let in.</summary>
    public async Task LoginAsync(string? password = null)
    {
        await _transport.WriteMessageAsync(TdsMessageType.Login, Login(integrated: false, federated: false, password), Ct);
        var response = await ReadAsync();
        Assert.Empty(response.Errors);
        Assert.True(response.LoggedIn);
    }

    /// <summary>Sends a statement and does not wait for its answer.</summary>
    public async Task SendBatchAsync(string sql, byte status = 0) =>
        await SendAsync(TdsMessageType.Batch, [.. Headers(), .. Encoding.Unicode.GetBytes(sql)], status);

    /// <summary>Sends a statement and reads its answer.</summary>
    public async Task<RawResponse> BatchAsync(string sql, byte status = 0)
    {
        await SendBatchAsync(sql, status);
        return await ReadAsync();
    }

    /// <summary>Sends an attention: the client's cancel.</summary>
    public Task AttentionAsync() => SendAsync(TdsMessageType.Attention, [], 0);

    /// <summary>
    /// Calls <c>sp_executesql</c> by its number, with the statement and one integer parameter; with
    /// <paramref name="twice"/>, two calls in the one request, which the server has no way to answer.
    /// </summary>
    public async Task<RawResponse> ExecuteSqlAsync(string sql, string name, int value, bool twice = false)
    {
        var call = new MemoryStream();
        void One()
        {
            call.Write([0xFF, 0xFF, 10, 0, 0, 0]);
            Text(call, sql);
            Text(call, $"{name} int");
            call.WriteByte((byte)name.Length);
            call.Write(Encoding.Unicode.GetBytes(name));
            call.Write([0x00, 0x26, 4, 4]);
            call.Write(BitConverter.GetBytes(value));
        }

        One();
        if (twice)
        {
            call.WriteByte(0xFF);
            One();
        }

        await SendAsync(TdsMessageType.Rpc, [.. Headers(), .. call.ToArray()], 0);
        return await ReadAsync();
    }

    /// <summary>
    /// Calls a procedure that runs a statement, with integer values that have no names, as Microsoft's JDBC
    /// driver does. Running a statement again takes no text: its handle is the first of the values.
    /// </summary>
    public async Task<RawResponse> CallAsync(ushort procedure, string? sql, string? declarations, params int[] values)
    {
        var call = new MemoryStream();
        call.Write([0xFF, 0xFF, (byte)procedure, 0, 0, 0]);
        switch (procedure)
        {
            case TdsRpc.ExecuteSql:
                Text(call, sql!);
                Text(call, declarations!);
                break;
            case TdsRpc.PrepareAndExecute:
                // The handle, null and to be handed back; then the declarations before the statement.
                call.Write([0x00, 0x01, 0x26, 4, 0]);
                Text(call, declarations!);
                Text(call, sql!);
                break;
        }

        foreach (var value in values)
        {
            call.Write([0x00, 0x00, 0x26, 4, 4]);
            call.Write(BitConverter.GetBytes(value));
        }

        await SendAsync(TdsMessageType.Rpc, [.. Headers(), .. call.ToArray()], 0);
        return await ReadAsync();
    }

    /// <summary>An unnamed nvarchar(4000) parameter.</summary>
    private static void Text(MemoryStream into, string value)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        into.Write([0x00, 0x00, 0xE7, 0x40, 0x1F, 0x09, 0x04, 0xD0, 0x00, 0x34]);
        into.Write(BitConverter.GetBytes((ushort)bytes.Length));
        into.Write(bytes);
    }

    /// <summary>Sends a message of any type, whole.</summary>
    public async Task SendAsync(byte type, byte[] payload, byte status)
    {
        if (status == 0)
        {
            await _transport.WriteMessageAsync(type, payload, Ct);
            return;
        }

        // One packet, with the status bits the test asks for beside the end-of-message mark.
        var packet = new byte[TdsTransport.HeaderLength + payload.Length];
        packet[0] = type;
        packet[1] = (byte)(0x01 | status);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        payload.CopyTo(packet, TdsTransport.HeaderLength);
        await _transport.Stream.WriteAsync(packet, Ct);
        await _transport.Stream.FlushAsync(Ct);
    }

    /// <summary>Reads one whole response and its tokens.</summary>
    public async Task<RawResponse> ReadAsync()
    {
        var message = await _transport.ReadMessageAsync(Ct);
        Assert.NotNull(message);
        Assert.Equal(TdsMessageType.Response, message.Type);
        return Parse(message.Payload);
    }

    /// <summary>Whether the server has closed the connection.</summary>
    public async Task<bool> ClosedAsync()
    {
        try
        {
            return await _transport.ReadMessageAsync(Ct) is null;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>Ends the connection without a word, as a program that is killed does; or closes it in order.</summary>
    public void Drop(bool abruptly)
    {
        if (abruptly && _tcp is not null)
        {
            _tcp.LingerState = new LingerOption(enable: true, seconds: 0);
        }

        _connection.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ building

    private static byte[] PreLoginMessage(byte encryption) =>
    [
        // Two options of five bytes and the terminator: the data starts at 11.
        0x00, 0x00, 11, 0x00, 6,
        0x01, 0x00, 17, 0x00, 1,
        0xFF,
        16, 0, 0, 0, 0, 0,
        encryption,
    ];

    /// <summary>The headers every request starts with: one, a transaction descriptor of no transaction.</summary>
    private static byte[] Headers()
    {
        var headers = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(headers, 22);
        BinaryPrimitives.WriteUInt32LittleEndian(headers.AsSpan(4), 18);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(headers.AsSpan(18), 1);
        return headers;
    }

    /// <summary>A login record with a user name and password, or asking for one of the logins the server has none of.</summary>
    private static byte[] Login(bool integrated, bool federated, string? password)
    {
        const int Fixed = 94;
        var data = new MemoryStream();
        var record = new byte[Fixed];

        void Text(int at, string value, bool scrambled = false)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(at), (ushort)(Fixed + data.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(at + 2), (ushort)value.Length);
            var bytes = Encoding.Unicode.GetBytes(value);
            if (scrambled)
            {
                for (var i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)(((bytes[i] << 4) | (bytes[i] >> 4)) ^ 0xA5);
                }
            }

            data.Write(bytes);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), 0x7400_0004);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), 4096);
        record[25] = integrated ? (byte)0x80 : (byte)0;
        record[27] = federated ? (byte)0x10 : (byte)0;
        Text(36, "desk-17");
        Text(40, integrated || federated ? string.Empty : TdsHost.User);
        Text(44, integrated || federated ? string.Empty : password ?? TdsHost.Key, scrambled: true);
        Text(48, "raw");
        Text(52, "chalk.example");
        if (federated)
        {
            // The extension field points at a four-byte offset, which points at the feature list.
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(56), (ushort)(Fixed + data.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(58), 4);
            var list = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(list, (uint)(Fixed + data.Length + 4));
            data.Write(list);
            // The federated-login feature, with two bytes of options, and the list's end.
            data.Write([0x02, 2, 0, 0, 0, 0x05, 0x01, 0xFF]);
        }

        Text(60, "raw");
        Text(64, string.Empty);
        Text(68, "chalk");
        var all = new byte[Fixed + data.Length];
        record.CopyTo(all, 0);
        data.ToArray().CopyTo(all, Fixed);
        BinaryPrimitives.WriteUInt32LittleEndian(all, (uint)all.Length);
        return all;
    }

    // ------------------------------------------------------------------ reading

    private static RawResponse Parse(ReadOnlySpan<byte> payload)
    {
        var response = new RawResponse();
        var types = new List<byte>();
        var at = 0;
        while (at < payload.Length)
        {
            var token = payload[at++];
            switch (token)
            {
                case 0xE3:
                    response.EnvironmentChanges.Add(payload[at + 2]);
                    at += 2 + BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
                    break;

                case 0xAB:
                    at += 2 + BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
                    break;

                case 0xAD:
                    response.LoggedIn = true;
                    at += 2 + BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
                    break;

                case 0xAA:
                {
                    var length = BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
                    var number = BinaryPrimitives.ReadInt32LittleEndian(payload[(at + 2)..]);
                    var chars = BinaryPrimitives.ReadUInt16LittleEndian(payload[(at + 8)..]);
                    response.Errors.Add((number, Encoding.Unicode.GetString(payload.Slice(at + 10, chars * 2))));
                    at += 2 + length;
                    break;
                }

                case 0xAE:
                    while (payload[at] != 0xFF)
                    {
                        at += 5 + (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[(at + 1)..]);
                    }

                    at++;
                    break;

                case 0xFD or 0xFE or 0xFF:
                    response.Done.Add((BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]), BinaryPrimitives.ReadInt64LittleEndian(payload[(at + 4)..])));
                    at += 12;
                    break;

                case 0x79:
                    at += 4;
                    break;

                case 0xAC:
                {
                    at += 2;
                    at += 1 + (payload[at] * 2);
                    at += 1 + 4 + 2;
                    Assert.Equal(TdsTypes.IntN, payload[at]);
                    at += 2;
                    var length = payload[at++];
                    response.Returned.Add(BinaryPrimitives.ReadInt32LittleEndian(payload[at..]));
                    at += length;
                    break;
                }

                case 0x81:
                {
                    var count = BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]);
                    at += 2;
                    types.Clear();
                    response.Columns.Clear();
                    for (var c = 0; c < count; c++)
                    {
                        at += 4 + 2;
                        var type = payload[at++];
                        types.Add(type);
                        at += type switch
                        {
                            TdsTypes.IntN or TdsTypes.BitN => 1,
                            TdsTypes.NVarChar => 2 + 5,
                            _ => throw new Xunit.Sdk.XunitException($"the raw client reads no column of type 0x{type:X2}"),
                        };
                        var chars = payload[at++];
                        response.Columns.Add(Encoding.Unicode.GetString(payload.Slice(at, chars * 2)));
                        at += chars * 2;
                    }

                    break;
                }

                case 0xD1:
                {
                    var row = new object?[types.Count];
                    for (var c = 0; c < row.Length; c++)
                    {
                        if (types[c] == TdsTypes.NVarChar)
                        {
                            var total = BinaryPrimitives.ReadUInt64LittleEndian(payload[at..]);
                            at += 8;
                            if (total == ulong.MaxValue)
                            {
                                continue;
                            }

                            var text = new MemoryStream();
                            while (true)
                            {
                                var chunk = BinaryPrimitives.ReadInt32LittleEndian(payload[at..]);
                                at += 4;
                                if (chunk == 0)
                                {
                                    break;
                                }

                                text.Write(payload.Slice(at, chunk));
                                at += chunk;
                            }

                            row[c] = Encoding.Unicode.GetString(text.ToArray());
                            continue;
                        }

                        var length = payload[at++];
                        row[c] = length switch
                        {
                            0 => null,
                            1 => payload[at] != 0,
                            2 => BinaryPrimitives.ReadInt16LittleEndian(payload[at..]),
                            4 => BinaryPrimitives.ReadInt32LittleEndian(payload[at..]),
                            _ => BinaryPrimitives.ReadInt64LittleEndian(payload[at..]),
                        };
                        at += length;
                    }

                    response.Rows.Add(row);
                    break;
                }

                default:
                    throw new Xunit.Sdk.XunitException($"the raw client reads no token 0x{token:X2}");
            }
        }

        return response;
    }
}
