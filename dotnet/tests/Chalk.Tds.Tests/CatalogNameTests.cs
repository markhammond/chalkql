namespace Chalk.Tds.Tests;

/// <summary>How a client names what it asks about: patterns of names, and calls of procedures written as statements.</summary>
public sealed class CatalogNameTests
{
    [Theory]
    [InlineData("%", "")]
    [InlineData("%", "trades")]
    [InlineData("trades", "trades")]
    [InlineData("TRADES", "trades")]
    [InlineData("tr%", "trades")]
    [InlineData("%des", "trades")]
    [InlineData("%a%e%", "trades")]
    [InlineData("%ab%abc", "ababxabc")]
    [InlineData("t_ades", "trades")]
    [InlineData("%_", "t")]
    [InlineData("[st]rades", "trades")]
    [InlineData("[r-u]rades", "trades")]
    [InlineData("[^a-c]rades", "trades")]
    [InlineData("trade[_]fees", "trade_fees")]
    [InlineData("100[%]", "100%")]
    [InlineData("a[[]b", "a[b")]
    [InlineData("a[]]b", "a]b")]
    [InlineData("a[b", "a[b")]
    [InlineData("caf\u00c9", "caf\u00e9")]
    public void A_pattern_matches(string pattern, string name) => Assert.True(NamePattern.Matches(pattern, name));

    [Theory]
    [InlineData("", "trades")]
    [InlineData("trade", "trades")]
    [InlineData("trades_", "trades")]
    [InlineData("_", "")]
    [InlineData("trade[_]fees", "tradesfees")]
    [InlineData("[^t]rades", "trades")]
    [InlineData("[a-c]rades", "trades")]
    [InlineData("%x%", "trades")]
    public void A_pattern_does_not_match(string pattern, string name) => Assert.False(NamePattern.Matches(pattern, name));

    /// <summary>A pattern a caller made to be slow is not: the work is bounded by the two lengths multiplied.</summary>
    [Fact]
    public void A_pattern_of_many_wildcards_is_answered() =>
        Assert.False(NamePattern.Matches(string.Concat(Enumerable.Repeat("%a", 2_000)) + "b", new string('a', 4_000)));

    [Fact]
    public void A_call_is_read_with_its_values_by_place_and_by_name()
    {
        var call = ProcedureCall.Read(
            "  EXEC [sys].[sp_tables] N'it''s', @table_owner = @P0 , @table_qualifier=NULL,@fUsePattern = -1 ;", [new TdsParameter("@P0", "main", Output: false)]);

        Assert.NotNull(call);
        Assert.Equal("sp_tables", call.Name);
        Assert.Equal<ProcedureArgument>(
            [new(null, "it's"), new("@table_owner", "main"), new("@table_qualifier", null), new("@fUsePattern", -1)], call.Arguments);
    }

    [Theory]
    [InlineData("sp_datatype_info_100 @ODBCVer=3", "sp_datatype_info_100", 1)]
    [InlineData("execute sp_pkeys 'trades'", "sp_pkeys", 1)]
    [InlineData("EXEC sys.sp_tables", "sp_tables", 0)]
    [InlineData("sp_spaceused N'[main].[trades]';", "sp_spaceused", 1)]
    public void A_call_is_read_however_a_client_writes_it(string sql, string name, int values)
    {
        var call = ProcedureCall.Read(sql, []);

        Assert.Equal(name, call?.Name);
        Assert.Equal(values, call?.Arguments.Count);
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[sp_tables]")]
    [InlineData("executed")]
    [InlineData("-- EXEC sp_tables")]
    public void Any_other_statement_is_not_a_call(string sql) => Assert.Null(ProcedureCall.Read(sql, []));

    [Theory]
    [InlineData("EXEC")]
    [InlineData("EXEC sp_tables; SELECT 1")]
    [InlineData("EXEC sp_tables 'a' 'b'")]
    [InlineData("EXEC sp_tables 'a',")]
    [InlineData("EXEC sp_tables 'a")]
    [InlineData("EXEC sp_tables @table_name = ")]
    [InlineData("EXEC sp_tables 1 + 1")]
    [InlineData("EXEC sp_tables @missing")]
    [InlineData("EXEC @status = sp_tables")]
    [InlineData("EXEC ('SELECT 1')")]
    [InlineData("EXEC other.sys.sp_tables")]
    public void What_begins_as_a_call_and_is_not_one_is_refused(string sql) =>
        Assert.Throws<TdsRefusal>(() => ProcedureCall.Read(sql, []));

    [Theory]
    [InlineData("sp_tables", "sp_tables")]
    [InlineData("sys.sp_tables", "sp_tables")]
    [InlineData("[sys].[sp_tables]", "sp_tables")]
    public void A_procedures_name_is_read_as_a_client_gives_it(string given, string name) => Assert.Equal(name, ProcedureCall.NameOf(given));
}
