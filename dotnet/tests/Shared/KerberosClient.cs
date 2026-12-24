using System.Runtime.InteropServices;

namespace Chalk.Tests.Shared;

/// <summary>A client's half of a Windows sign-in, by MIT's library: the tokens a desktop would send.</summary>
public sealed unsafe class KerberosClient : IDisposable
{
    private readonly delegate* unmanaged<uint*, Buffer*, Oid*, nint*, uint> _importName;
    private readonly delegate* unmanaged<uint*, nint, nint*, nint, Oid*, uint, uint, nint, Buffer*, nint, Buffer*, uint*, uint*, uint> _start;
    private readonly string _service;
    private readonly bool _mutual;
    private nint _context;

    public KerberosClient(KerberosRealm realm, string service = "MSSQLSvc@" + KerberosRealm.Host, bool mutual = true)
    {
        var library = NativeLibrary.Load(realm.ClientLibrary);
        _importName = (delegate* unmanaged<uint*, Buffer*, Oid*, nint*, uint>)NativeLibrary.GetExport(library, "gss_import_name");
        _start = (delegate* unmanaged<uint*, nint, nint*, nint, Oid*, uint, uint, nint, Buffer*, nint, Buffer*, uint*, uint*, uint>)NativeLibrary.GetExport(library, "gss_init_sec_context");
        _service = service;
        _mutual = mutual;
    }

    /// <summary>The next token to send, given the server's last; null when the client has none to send.</summary>
    public byte[]? Next(byte[]? fromServer)
    {
        byte[] hostBased = [0x2a, 0x86, 0x48, 0x86, 0xf7, 0x12, 0x01, 0x02, 0x01, 0x04];
        byte[] negotiate = [0x2b, 0x06, 0x01, 0x05, 0x05, 0x02];
        var target = System.Text.Encoding.ASCII.GetBytes(_service);
        fixed (byte* h = hostBased, n = negotiate, t = target, f = fromServer)
        {
            uint minor;
            uint flags;
            nint name;
            var nameType = new Oid { Length = (uint)hostBased.Length, Elements = h };
            var mechanism = new Oid { Length = (uint)negotiate.Length, Elements = n };
            var text = new Buffer { Length = (nuint)target.Length, Value = t };
            var input = new Buffer { Length = (nuint)(fromServer?.Length ?? 0), Value = f };
            Buffer output = default;
            if (_importName(&minor, &text, &nameType, &name) != 0)
            {
                throw new InvalidOperationException("The service's name was not taken.");
            }

            nint context = _context;
            _start(&minor, 0, &context, name, &mechanism, _mutual ? 0x2u : 0u, 0, 0, fromServer is null ? null : &input, 0, &output, &flags, null);
            _context = context;
            return output.Length == 0 ? null : new ReadOnlySpan<byte>(output.Value, (int)output.Length).ToArray();
        }
    }

    public void Dispose()
    {
    }

    private struct Oid
    {
        public uint Length;
        public byte* Elements;
    }

    private struct Buffer
    {
        public nuint Length;
        public byte* Value;
    }
}
