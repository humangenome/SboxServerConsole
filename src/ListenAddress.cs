using System.Net;
using System.Net.Sockets;

namespace SboxServerConsole;

// The address the dashboard and HTTP API answer on (http-bind).
//
// Anything that isn't plainly an address is refused instead of guessed at: a guess that
// lands on "every address" opens the API to the network without anyone asking for that.
public static class ListenAddress
{
    public const string ThisComputer = "127.0.0.1";
    public const string EveryAddress = "0.0.0.0";

    // Accepts nothing (this computer only), 0.0.0.0 or its wildcard spellings * and +,
    // localhost, or one IPv4 address. `address` comes back as a plain IPv4 address.
    // IPv6 addresses are refused, ::1 included: on Linux .NET's HttpListener can't listen on one.
    public static bool TryRead(string? value, out string address)
    {
        address = ThisComputer;
        var text = (value ?? "").Trim();
        switch (text.ToLowerInvariant())
        {
            case "":
                return true;
            // Not looked up: a computer may answer "localhost" with ::1, and then
            // http://127.0.0.1 would find nothing.
            case "localhost":
                return true;
            case EveryAddress or "*" or "+":
                address = EveryAddress;
                return true;
        }

        // TryParse also reads short forms, and "0" is 0.0.0.0. Only the full form counts.
        if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != text)
            return false;
        address = text;
        return true;
    }

    public static bool IsThisComputerOnly(string address)
        => IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip);

    // Whether a request that came in on the address `local` may be answered. While http-bind is
    // this computer only, `local` has to be a loopback address, and one that isn't known is refused.
    //
    // On Windows the port belongs to HTTP.sys, which takes connections on every address and sorts
    // them by the address in the prefix. Microsoft says not to rely on that for security:
    // https://learn.microsoft.com/en-us/windows/win32/http/urlprefix-strings
    public static bool MayAnswer(string httpBind, IPAddress? local)
    {
        if (!IsThisComputerOnly(httpBind)) return true;
        if (local is null) return false;
        // ::ffff:127.0.0.1 is an IPv4 address written as IPv6.
        return IPAddress.IsLoopback(local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local);
    }

    // HttpListener writes "every address" as "+" and refuses 0.0.0.0.
    public static string ListenerPrefix(string address, int port)
        => $"http://{(address == EveryAddress ? "+" : address)}:{port}/";
}
