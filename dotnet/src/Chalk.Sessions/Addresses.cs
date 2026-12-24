using System.Net;
using System.Net.Sockets;

namespace Chalk.Sessions;

/// <summary>
/// Whether a connection comes from the address its owner signed in from: exactly, by default, or
/// within a prefix per address family, or not checked at all.
/// </summary>
internal sealed class AddressRule(ChalkSessionOptions options)
{
    /// <summary>The address as it is compared: an IPv4 address carried in IPv6 is the IPv4 address.</summary>
    public static IPAddress Normal(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public bool Matches(string signedInFrom, IPAddress? caller)
    {
        if (!options.CheckAddress)
        {
            return true;
        }

        if (caller is null || !IPAddress.TryParse(signedInFrom, out var signedIn))
        {
            return false;
        }

        var a = Normal(signedIn);
        var b = Normal(caller);
        if (IPAddress.IsLoopback(a) && IPAddress.IsLoopback(b))
        {
            // This machine, by either of its names: a browser reaches localhost as ::1 and a database client as 127.0.0.1.
            return true;
        }

        if (a.AddressFamily != b.AddressFamily)
        {
            return false;
        }

        var prefix = a.AddressFamily == AddressFamily.InterNetwork ? options.IPv4PrefixLength : options.IPv6PrefixLength;
        return SamePrefix(a, b, prefix);
    }

    /// <summary>Whether the first <paramref name="bits"/> bits of two addresses of one family agree.</summary>
    public static bool SamePrefix(IPAddress a, IPAddress b, int bits)
    {
        var x = a.GetAddressBytes();
        var y = b.GetAddressBytes();
        var whole = bits / 8;
        for (var i = 0; i < whole; i++)
        {
            if (x[i] != y[i])
            {
                return false;
            }
        }

        var rest = bits % 8;
        if (rest == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - rest));
        return (x[whole] & mask) == (y[whole] & mask);
    }
}

/// <summary>
/// Failed logins, counted per address over a window, so that guessing at keys is refused past a limit. An
/// IPv6 address is counted per /64, since a host may hold many addresses within one.
/// </summary>
internal sealed class FailedLogins(int most, TimeSpan window, TimeProvider clock)
{
    /// <summary>Beyond this many addresses, those whose window has passed are forgotten.</summary>
    private const int Tracked = 100_000;

    private readonly Dictionary<string, Queue<DateTimeOffset>> _byAddress = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Whether <paramref name="address"/> has failed as often as it may within the window.</summary>
    public bool Exhausted(IPAddress? address)
    {
        lock (_gate)
        {
            return _byAddress.TryGetValue(Bucket(address), out var failures)
                && Prune(failures) >= most;
        }
    }

    public void Failed(IPAddress? address)
    {
        lock (_gate)
        {
            var bucket = Bucket(address);
            if (!_byAddress.TryGetValue(bucket, out var failures))
            {
                if (_byAddress.Count >= Tracked)
                {
                    foreach (var stale in _byAddress.Where(e => Prune(e.Value) == 0).Select(e => e.Key).ToList())
                    {
                        _byAddress.Remove(stale);
                    }
                }

                failures = new Queue<DateTimeOffset>();
                _byAddress[bucket] = failures;
            }

            failures.Enqueue(clock.GetUtcNow());
            Prune(failures);
        }
    }

    private int Prune(Queue<DateTimeOffset> failures)
    {
        var since = clock.GetUtcNow() - window;
        while (failures.Count > 0 && failures.Peek() <= since)
        {
            failures.Dequeue();
        }

        return failures.Count;
    }

    private static string Bucket(IPAddress? address)
    {
        if (address is null)
        {
            return "none";
        }

        var normal = AddressRule.Normal(address);
        if (normal.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return normal.ToString();
        }

        var bytes = normal.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}
