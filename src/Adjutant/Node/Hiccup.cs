using System.Text.RegularExpressions;

namespace Adjutant.Node;

/// <summary>
/// Registries and Git hosts drop a connection now and then. That is no reason to fail somebody's release, so such an
/// error, and only such an error, is tried again. What was already built or downloaded is cached.
/// </summary>
public static partial class Hiccup
{
    private const int Tries = 3;

    [GeneratedRegex(@"connection reset by peer|unexpected EOF|early EOF|error reading from server: EOF|: EOF\b|TLS handshake timeout|unexpected disconnect|RPC failed|temporary failure in name resolution|toomanyrequests: retry|\b50[234] (Bad Gateway|Service (Temporarily )?Unavailable|Gateway Time-?out)|returned error: 50[234]|registry answered 50[234]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Passing();

    /// <summary>Tools say why they gave up at the end; anything before that is a build talking.</summary>
    public static bool Is(string error) => Passing().IsMatch(error.Length > 1500 ? error[^1500..] : error);

    public static async Task<Proc.Result> Run(Func<Task<Proc.Result>> work, Action<string> log, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            var r = await work();
            if (r.Ok || n == Tries || !Is(r.Err)) return r;
            log("The connection to a registry or Git host broke. Trying again");
            await Task.Delay(TimeSpan.FromSeconds(4 * n), ct);
        }
    }

    public static async Task Run(Func<Task> work, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            try { await work(); return; }
            catch (DockerException e) when (n < Tries && Is(e.Message)) { await Task.Delay(TimeSpan.FromSeconds(4 * n), ct); }
        }
    }
}
