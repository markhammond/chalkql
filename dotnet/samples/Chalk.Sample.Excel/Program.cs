using Chalk.Sample.Excel;

// ChalkQL over SQL Server's protocol, for Excel's own SQL Server connector: see README.md.
await using var app = await SampleHost.BuildAsync(args);
await app.RunAsync();
