namespace telnet_cs.Server;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Protocol;
using telnet_cs.Transport;

/// <summary>
/// Server-role terminated reads: terminator-bounded line reads over the session pump plus the shared first-terminator cutter. Split from <see cref="ServerSession"/>; wire behavior is unchanged.
/// </summary>
public partial class ServerSession
{
    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="terminator"/> is located.
    /// </summary>
    /// <param name="terminator">The terminator.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(string terminator)
    {
        return TerminatedReadAsync(terminator, TimeSpan.FromMilliseconds(DefaultTimeoutMs));
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="terminator"/> is located.
    /// </summary>
    /// <param name="terminator">The terminator.</param>
    /// <param name="timeout">The timeout.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(string terminator, TimeSpan timeout)
    {
        return TerminatedReadAsync(terminator, timeout, 1);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="regex"/> is located.
    /// </summary>
    /// <param name="regex">The regex to match.</param>
    /// <param name="timeout">The timeout.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(Regex regex, TimeSpan timeout)
    {
        return TerminatedReadAsync(regex, timeout, 1);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as any of the <paramref name="terminators"/> is located.
    /// </summary>
    /// <param name="terminators">The terminators to search for.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(IEnumerable<string> terminators)
    {
        return TerminatedReadAsync(terminators, TimeSpan.FromMilliseconds(DefaultTimeoutMs));
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as any of the <paramref name="terminators"/> is located.
    /// </summary>
    /// <param name="terminators">The terminators to search for.</param>
    /// <param name="timeout">The timeout.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(IEnumerable<string> terminators, TimeSpan timeout)
    {
        return TerminatedReadAsync(terminators, timeout, 1);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as any of the <paramref name="regexes"/> is matched.
    /// </summary>
    /// <param name="regexes">The regexes to match.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(IEnumerable<Regex> regexes)
    {
        return TerminatedReadAsync(regexes, TimeSpan.FromMilliseconds(DefaultTimeoutMs));
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as any of the <paramref name="regexes"/> is matched.
    /// </summary>
    /// <param name="regexes">The regexes to match.</param>
    /// <param name="timeout">The timeout.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(IEnumerable<Regex> regexes, TimeSpan timeout)
    {
        return TerminatedReadAsync(regexes, timeout, 1);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="terminator"/> is located.
    /// </summary>
    /// <param name="terminator">The terminator.</param>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <param name="millisecondSpin">The millisecond spin between each read from the session.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(string terminator, TimeSpan timeout, int millisecondSpin)
    {
        return TerminatedReadAsync(terminator, timeout, millisecondSpin, CancellationToken.None);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="terminator"/> is located.
    /// </summary>
    /// <param name="terminator">The terminator.</param>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <param name="millisecondSpin">The millisecond spin between each read from the session.</param>
    /// <param name="cancellationToken">Token to cancel the read.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(string terminator, TimeSpan timeout, int millisecondSpin, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(terminator);
        return ReadThroughTerminatorAsync(s => FindFirstTerminatorEnd(s, terminator), timeout, millisecondSpin,
            MaxTerminatedReadChars ?? Settings.MaxTerminatedReadChars, cancellationToken);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="regex"/> is matched.
    /// </summary>
    /// <param name="regex">The regex to match.</param>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <param name="millisecondSpin">The millisecond spin between each read from the session.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(Regex regex, TimeSpan timeout, int millisecondSpin)
    {
        return TerminatedReadAsync(regex, timeout, millisecondSpin, CancellationToken.None);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as the <paramref name="regex"/> is matched.
    /// </summary>
    /// <param name="regex">The regex to match.</param>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <param name="millisecondSpin">The millisecond spin between each read from the session.</param>
    /// <param name="cancellationToken">Token to cancel the read.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(Regex regex, TimeSpan timeout, int millisecondSpin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(regex);
        return ReadThroughTerminatorAsync(s => FindFirstRegexEnd(s, regex), timeout, millisecondSpin,
            MaxTerminatedReadChars ?? Settings.MaxTerminatedReadChars, cancellationToken);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as any of the <paramref name="terminators"/> is located.
    /// </summary>
    /// <param name="terminators">The terminators to search for.</param>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <param name="millisecondSpin">The millisecond spin between each read from the session.</param>
    /// <param name="cancellationToken">Token to cancel the read.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(IEnumerable<string> terminators, TimeSpan timeout, int millisecondSpin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(terminators);
        string[] patterns = [.. terminators];
        ValidateTerminators(patterns);
        return ReadThroughTerminatorAsync(s => FindFirstTerminatorEnd(s, patterns), timeout, millisecondSpin,
            MaxTerminatedReadChars ?? Settings.MaxTerminatedReadChars, cancellationToken);
    }

    /// <summary>
    /// Reads asynchronously from the session, terminating as soon as any of the <paramref name="regexes"/> is matched.
    /// </summary>
    /// <param name="regexes">The regexes to match.</param>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <param name="millisecondSpin">The millisecond spin between each read from the session.</param>
    /// <param name="cancellationToken">Token to cancel the read.</param>
    /// <returns>Any text read from the session.</returns>
    public Task<string> TerminatedReadAsync(IEnumerable<Regex> regexes, TimeSpan timeout, int millisecondSpin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(regexes);
        Regex[] patterns = [.. regexes];
        foreach (var pattern in patterns)
        {
            ArgumentNullException.ThrowIfNull(pattern, nameof(regexes));
        }

        return ReadThroughTerminatorAsync(s => FindFirstRegexEnd(s, patterns), timeout, millisecondSpin,
            MaxTerminatedReadChars ?? Settings.MaxTerminatedReadChars, cancellationToken);
    }
}
