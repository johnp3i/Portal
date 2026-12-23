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
        "237_SeedColdOutreachModuleAndAssistant.sql",
        "238_CreateOutreachLookupTables.sql",
        "239_CreateOutreachReportingTables.sql",
        "241_AddSenderAccountLastTestPassed.sql",
        "243_CreateOutreachMarketTable.sql",
        "240_CreateOutreachInboxTables.sql",
        "244_CreateProspectAnonymisation.sql"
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
        CREATE TABLE [portal].[BusinessProfile] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [CompanyRegistrationNumber] NVARCHAR(50) NULL);
        CREATE TABLE [sales].[ProspectCampaign] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [Name] NVARCHAR(200) NOT NULL, [SalesProductId] INT NULL, [Description] NVARCHAR(MAX) NULL, [Market] NVARCHAR(200) NULL,
            [StartDate] DATE NULL, [EndDate] DATE NULL, [WeeklyCallTarget] INT NOT NULL DEFAULT (0), [OwnerUserId] NVARCHAR(450) NULL,
            [Status] TINYINT NOT NULL DEFAULT (2), [Notes] NVARCHAR(MAX) NULL, [CreatedAtUtc] DATETIME NOT NULL DEFAULT (GETUTCDATE()));
        CREATE TABLE [sales].[Prospect] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [ProspectCampaignId] INT NOT NULL, [Name] NVARCHAR(200) NOT NULL, [Segment] NVARCHAR(100) NULL, [Location] NVARCHAR(150) NULL,
            [BusinessType] NVARCHAR(150) NULL, [PublicContactRole] NVARCHAR(200) NULL, [Phone] NVARCHAR(60) NULL, [Email] NVARCHAR(320) NULL,
            [Website] NVARCHAR(300) NULL, [PublicEvidence] NVARCHAR(MAX) NULL, [WhyFit] NVARCHAR(MAX) NULL, [ResearchSourceUrl] NVARCHAR(500) NULL,
            [RecommendedFirstContact] NVARCHAR(300) NULL, [IcpFitScore] TINYINT NOT NULL DEFAULT (0), [PainProbabilityScore] TINYINT NOT NULL DEFAULT (0),
            [AccessibilityScore] TINYINT NOT NULL DEFAULT (0), [LearningValueScore] TINYINT NOT NULL DEFAULT (0), [Status] TINYINT NOT NULL DEFAULT (1),
            [AssignedToUserId] NVARCHAR(450) NULL, [NextAction] NVARCHAR(300) NULL, [NextActionDate] DATE NULL, [NextActionTime] TIME(0) NULL,
            [NextActionContactName] NVARCHAR(200) NULL, [NextActionPhone] NVARCHAR(60) NULL, [NextActionEmail] NVARCHAR(320) NULL,
            [ConvertedLeadRequestId] INT NULL, [ConvertedAtUtc] DATETIME NULL, [ImportRowId] NVARCHAR(40) NULL,
            [CreatedAtUtc] DATETIME NOT NULL DEFAULT (GETUTCDATE()));
        CREATE TABLE [sales].[ProspectActivity] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NULL, [ProspectId] INT NULL,
            [ActivityTypeId] TINYINT NULL, [OccurredAtUtc] DATETIME NULL, [PerformedByUserId] NVARCHAR(450) NULL, [Sentiment] TINYINT NULL,
            [IsFollowUp] BIT NOT NULL DEFAULT (0), [Outcome] NVARCHAR(200) NULL, [Notes] NVARCHAR(MAX) NULL, [NextAction] NVARCHAR(300) NULL,
            [NextActionDate] DATE NULL, [NextActionTime] TIME(0) NULL, [NextActionContactName] NVARCHAR(200) NULL,
            [NextActionPhone] NVARCHAR(60) NULL, [NextActionEmail] NVARCHAR(320) NULL, [CreatedAtUtc] DATETIME NOT NULL DEFAULT (GETUTCDATE()));
        CREATE TABLE [sales].[ActivitySelfEvaluation] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [ProspectActivityId] INT NOT NULL, [EvaluatorUserId] NVARCHAR(450) NOT NULL, [Observations] NVARCHAR(2000) NULL,
            [Strengths] NVARCHAR(2000) NULL, [NextImprovement] NVARCHAR(2000) NULL, [PreCallObjective] NVARCHAR(1000) NULL,
            [PreCallFocus] NVARCHAR(1000) NULL, [CreatedAtUtc] DATETIME NOT NULL DEFAULT (GETUTCDATE()));
        CREATE TABLE [dbo].[Plan] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Slug] NVARCHAR(50) NOT NULL);
        CREATE TABLE [dbo].[PlatformConfig] ([Key] NVARCHAR(256) NOT NULL PRIMARY KEY, [Value] NVARCHAR(MAX) NOT NULL,
            [Description] NVARCHAR(500) NULL, [LastModifiedAtUtc] DATETIME NOT NULL DEFAULT (GETUTCDATE()));
        CREATE TABLE [dbo].[PlanFeature] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [PlanId] INT NOT NULL,
            [ModuleName] NVARCHAR(50) NOT NULL, [IsIncluded] BIT NOT NULL, [AccessLevel] NVARCHAR(20) NULL);
        CREATE TABLE [notification].[AssistantType] ([Id] INT NOT NULL PRIMARY KEY, [Key] NVARCHAR(50) NOT NULL UNIQUE,
            [Name] NVARCHAR(100) NOT NULL, [Description] NVARCHAR(300) NOT NULL, [RecipientKind] NVARCHAR(20) NOT NULL,
            [IsCustomerFacing] BIT NOT NULL);
        CREATE TABLE [notification].[BusinessAssistantSetting] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [BusinessId] INT NOT NULL,
            [AssistantTypeId] INT NOT NULL, [IsEnabled] BIT NOT NULL DEFAULT (1),
            [RecipientOverride] NVARCHAR(MAX) NULL, [IsRecipientOwnerIncluded] BIT NOT NULL DEFAULT (1));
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
