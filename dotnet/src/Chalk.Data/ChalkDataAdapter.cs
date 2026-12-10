using System.Data.Common;

namespace Chalk.Data;

/// <summary>
/// Fills a <see cref="System.Data.DataSet"/> or <see cref="System.Data.DataTable"/> from a ChalkQL query.
/// ChalkQL has no statements that change data, so an adapter fills and never updates.
/// </summary>
public sealed class ChalkDataAdapter : DbDataAdapter
{
    public ChalkDataAdapter()
    {
    }

    public ChalkDataAdapter(ChalkCommand selectCommand)
    {
        SelectCommand = selectCommand;
    }

    public ChalkDataAdapter(string selectCommandText, ChalkConnection connection)
    {
        SelectCommand = new ChalkCommand(selectCommandText, connection);
    }

    public new ChalkCommand? SelectCommand
    {
        get => (ChalkCommand?)base.SelectCommand;
        set => base.SelectCommand = value;
    }
}
