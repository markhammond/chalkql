using System.Globalization;

namespace Chalk.Data;

/// <summary>
/// A <see cref="ChalkCommand"/> ran past its <see cref="ChalkCommand.CommandTimeout"/>, and was
/// cancelled.
/// </summary>
public sealed class CommandTimeoutException : ChalkException
{
    internal CommandTimeoutException(TimeSpan timeout, Exception? innerException)
        : base(
            ChalkErrorCodes.CommandTimeout,
            string.Create(
                CultureInfo.InvariantCulture,
                $"The command ran past its CommandTimeout of {timeout.TotalSeconds} seconds, and was cancelled. Raise CommandTimeout, or set it to 0 for no limit."),
            innerException)
    {
        Timeout = timeout;
    }

    /// <summary>The timeout the command ran past.</summary>
    public TimeSpan Timeout { get; }
}
