using MySqlConnector;

if (args.Length != 2 || args[0] != "--file")
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/SqlMigrationRunner -- --file <migration.sql>");
    return 2;
}

var migrationPath = Path.GetFullPath(args[1]);
if (!File.Exists(migrationPath))
{
    Console.Error.WriteLine($"Migration file not found: {migrationPath}");
    return 2;
}

var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__MySql")
    ?? ReadConnectionString(Path.Combine(Directory.GetCurrentDirectory(), ".env.local"));
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("ConnectionStrings__MySql is not configured.");
    return 2;
}

await using var connection = new MySqlConnection(connectionString);
await connection.OpenAsync();
await using var command = connection.CreateCommand();
command.CommandText = await File.ReadAllTextAsync(migrationPath);
await command.ExecuteNonQueryAsync();

Console.WriteLine($"Applied migration: {Path.GetFileName(migrationPath)}");
return 0;

static string? ReadConnectionString(string envPath)
{
    if (!File.Exists(envPath)) return null;
    const string key = "ConnectionStrings__MySql=";
    var line = File.ReadLines(envPath).FirstOrDefault(value => value.StartsWith(key, StringComparison.Ordinal));
    return line?[key.Length..];
}
