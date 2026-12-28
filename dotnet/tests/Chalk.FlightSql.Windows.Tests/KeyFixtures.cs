using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using static Chalk.FlightSql.Windows.Tests.Odbc;

namespace Chalk.FlightSql.Windows.Tests;

/// <summary>Connection keys made for the refusals, in the form the sample host issues them.</summary>
internal static class KeyFixtures
{
    /// <summary>A key in the form the server issues, that it never issued: <c>cqk_</c> and 43 base64url characters.</summary>
    public static string Unknown() => "cqk_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// A key for <paramref name="subject"/> that expired yesterday, written into the sample host's key
    /// database as its key store writes one: its hash, never the key. Nothing else here can make a key old
    /// without waiting for its lifetime to pass, and the tests wait on no clock.
    /// </summary>
    public static string Expired(string subject, string userName)
    {
        var key = Unknown();
        var now = DateTimeOffset.UtcNow;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = KeysDatabase, Mode = SqliteOpenMode.ReadWrite }.ToString());
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO connection_keys (id, subject, user_name, label, hash, created, expires, last_used, revoked)
            VALUES ($id, $subject, $user_name, 'expired, made by the ODBC tests', $hash, $created, $expires, NULL, NULL)
            """;
        insert.Parameters.AddWithValue("$id", "expired-" + Guid.NewGuid().ToString("N"));
        insert.Parameters.AddWithValue("$subject", subject);
        insert.Parameters.AddWithValue("$user_name", userName);
        insert.Parameters.AddWithValue("$hash", SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        insert.Parameters.AddWithValue("$created", now.AddDays(-91).ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("$expires", now.AddDays(-1).ToUnixTimeMilliseconds());
        Assert.Equal(1, insert.ExecuteNonQuery());
        return key;
    }
}
