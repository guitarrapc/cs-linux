# Samples

Applications built on the CsLinux library. Each is a project of its own
that references `src/CsLinux.Core`; run it from its directory with
`dotnet run`.

| Sample | What it shows |
| --- | --- |
| [Playground](Playground) | A SharpLab-style playground for C# and Go: programs compiled on the host and run in machines restored from a snapshot, one per run |
| [AspNetCoreDatabases](AspNetCoreDatabases) | An ASP.NET Core app whose Valkey (cache) and PostgreSQL run in machines of its own process, from their official images, with their data in volumes |
| [LambdaWebFunction](LambdaWebFunction) | Apache httpd's image served from AWS Lambda Web Functions: a NativeAOT package that restores a machine with the server already running on each cold start |
