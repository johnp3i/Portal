using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Services;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Creates a throwaway SQL Server database with minimal stand-ins for the tables the outreach
/// migrations depend on, then runs the real migrations 235, 236 and 237 against it. Dropped on
/// dispose. Requires PORTAL_TEST_SQL_CONNECTION (a connection string to the master database);
/// tests skip when the server is unreachable.
/// </summary>
public sealed class OutreachSqlFixture : IAsyncLifetime
{
    private static readonly string MasterConnectionString =
        Environment.GetEnvironmentVariable("PORTAL_TEST_SQL_CONNECTION")
        ?? "Server=127.0.0.1;Database=master;User ID=sa;Password=YourStrong!Passw0rd;TrustServerCertificate=True;Connect Timeout=5";

    private static readonly string[] MigrationFiles =
    {
        "235_CreateOutreachSchemaAndTables.sql",
        "236_AlterProspectCampaignAndProspectForOutreach.sql",
        "237_SeedColdOutreachModuleAndAssistant.sql"
    };

    public string DatabaseName { get; } = "Portal_Outreach_Test_" + Guid.NewGuid().ToString("N")[..8];

    public bool IsAvailable { get; private set; }

    public string? UnavailableReason { get; private set; }

    public string ConnectionString => new SqlConnectionStringBuilder(MasterConnectionString) { InitialCatalog = DatabaseName }.ConnectionString;

    /// <summary>Seeded ids: business 1 is the pilot business, campaign 1 belongs to it.</summary>
    public const int BusinessId = 1;
    public const int CampaignId = 1;

    public async Task InitializeAsync()
    {
        var migrationsFolder = FindMigrationsFolder();
        if (migrationsFolder == null)
        {
            UnavailableReason = "Portal.Database/Migrations not found.";
            return;
        }

        try
        {
            await using (var master = new SqlConnection(MasterConnectionString))
            {
                await master.OpenAsync();
                await ExecuteBatchesAsync(master, $"CREATE DATABASE [{DatabaseName}];");
            }
        }
        catch (Exception ex)
        {
            UnavailableReason = "SQL Server not reachable: " + ex.Message;
            return;
        }

        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await ExecuteBatchesAsync(connection, StubSchema);

        foreach (var file in MigrationFiles)
        {
            var script = await File.ReadAllTextAsync(Path.Combine(migrationsFolder, file));
            script = script.Replace("USE [Portal]", $"USE [{DatabaseName}]");
            await ExecuteBatchesAsync(connection, script);
        }

        IsAvailable = true;
    }

    public async Task DisposeAsync()
    {
        if (!IsAvailable)
            return;

        try
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(MasterConnectionString);
            await master.OpenAsync();
            await ExecuteBatchesAsync(master, $@"
                IF DB_ID('{DatabaseName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{DatabaseName}];
                END");
        }
        catch (Exception ex)
        {
            // Best-effort cleanup of a throwaway database.
        }
    }

    /// <summary>A fresh context on the test database; the tenant id is irrelevant for outreach repositories.</summary>
    public PortalDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlServer(ConnectionString)
            .Options;
        var tenant = new Mock<ICurrentTenantService>();
        tenant.Setup(t => t.CurrentBusinessId).Returns(BusinessId);
        return new PortalDbContext(options, tenant.Object);
    }

    /// <summary>Runs a statement on the test database and returns the first column of the first row.</summary>
    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        var result = await command.ExecuteScalarAsync();
        return result == DBNull.Value ? null : result;
    }

    /// <summary>Inserts a prospect in campaign 1 and returns its id.</summary>
    public async Task<int> InsertProspectAsync(string? email = null)
    {
        var value = email == null ? "NULL" : $"N'{email.Replace("'", "''")}'";
        var normalized = email == null ? "NULL" : $"N'{email.Trim().ToLowerInvariant().Replace("'", "''")}'";
        var result = await ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail])
            VALUES ({BusinessId}, {CampaignId}, N'Prospect', {value}, {normalized});
            SELECT CAST(SCOPE_IDENTITY() AS INT);");
        return (int)result!;
    }

    private static async Task ExecuteBatchesAsync(SqlConnection connection, string script)
    {
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(batch))
                continue;
            await using var command = new SqlCommand(batch, connection) { CommandTimeout = 60 };
            await command.ExecuteNonQueryAsync();
        }
    }

    private static string? FindMigrationsFolder()
    {
        var directory = AppDomain.CurrentDomain.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            var candidate = Path.Combine(directory, "Portal.Database", "Migrations");
            if (File.Exists(Path.Combine(candidate, MigrationFiles[0])))
                return candidate;
            var parent = Directory.GetParent(directory);
            if (parent == null)
                break;
            directory = parent.FullName;
        }
        return null;
    }

    /// <summary>Only the columns the outreach migrations and these tests touch.</summary>
    private const string StubSchema = @"
        EXEC('CREATE SCHEMA [portal]');
        EXEC('CREATE SCHEMA [sales]');
        EXEC('CREATE SCHEMA [notification]');
        GO
        CREATE TABLE [portal].[Business] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Name] NVARCHAR(200) NOT NULL);
        CREATE TABLE [sales].[ProspectCampaign] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [Name] NVARCHAR(200) NOT NULL, [Market] NVARCHAR(200) NULL);
        CREATE TABLE [sales].[Prospect] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [ProspectCampaignId] INT NOT NULL, [Name] NVARCHAR(200) NOT NULL, [Email] NVARCHAR(320) NULL);
        CREATE TABLE [sales].[ProspectActivity] ([Id] INT IDENTITY(1,1) PRIMARY KEY);
        CREATE TABLE [dbo].[Plan] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Slug] NVARCHAR(50) NOT NULL);
        CREATE TABLE [dbo].[PlanFeature] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [PlanId] INT NOT NULL,
            [ModuleName] NVARCHAR(50) NOT NULL, [IsIncluded] BIT NOT NULL, [AccessLevel] NVARCHAR(20) NULL);
        CREATE TABLE [notification].[AssistantType] ([Id] INT NOT NULL PRIMARY KEY, [Key] NVARCHAR(50) NOT NULL UNIQUE,
            [Name] NVARCHAR(100) NOT NULL, [Description] NVARCHAR(300) NOT NULL, [RecipientKind] NVARCHAR(20) NOT NULL,
            [IsCustomerFacing] BIT NOT NULL);
        CREATE TABLE [notification].[BusinessAssistantSetting] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [AssistantTypeId] INT NOT NULL, [IsEnabled] BIT NOT NULL DEFAULT (1));
        GO
        INSERT INTO [portal].[Business] ([Name]) VALUES (N'3 Inventors Limited'), (N'Other Business');
        INSERT INTO [dbo].[Plan] ([Slug]) VALUES ('enterprise');
        INSERT INTO [sales].[ProspectCampaign] ([BusinessId], [Name]) VALUES (1, N'Pilot campaign'), (2, N'Other campaign');";
}

[CollectionDefinition(Name)]
public sealed class OutreachSqlCollection : ICollectionFixture<OutreachSqlFixture>
{
    public const string Name = "Outreach SQL";
}
