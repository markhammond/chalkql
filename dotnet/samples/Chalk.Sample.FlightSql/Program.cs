using Chalk.Sample.FlightSql;

// ChalkQL over Arrow Flight SQL, for Excel through Apache's Flight SQL ODBC driver: see README.md.
await using var app = await SampleHost.BuildAsync(args);
await app.RunAsync();
