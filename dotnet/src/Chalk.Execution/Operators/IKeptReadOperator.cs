using Chalk.Sources;

namespace Chalk.Execution.Operators;

/// <summary>
/// A read of a source outside the engine's epochs, a database's, whose rows a standing view keeps from
/// one update to the next (D340). A maintained view asks it whether the read it computed from still
/// stands before it runs it, and compares one whole read with another.
/// </summary>
internal interface IKeptReadOperator : IBatchOperator
{
    /// <summary>
    /// The read as the view keeps it, where it still stands: bound as it would be now, and with none of
    /// its tables named by a refresh since. Null where the source has to be asked.
    /// </summary>
    KeptRead? Standing();

    /// <summary>The read the last run gave, to its end; null when it did not get there, or nothing keeps it.</summary>
    KeptRead? Whole { get; }
}
