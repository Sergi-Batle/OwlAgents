using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Text;
using Microsoft.Data.SqlClient;
using Xunit;

namespace OwlAgents.Tests.Integration;

// Uses a disposable database on local SQL Express. OWLAGENTS_TEST_DATABASE can
// select a unique instance; never point this fixture at an application database.
public sealed class IntegrationDatabaseFixture : IDisposable
{
    public static string DatabaseName { get; } = ResolveDatabaseName(
        Environment.GetEnvironmentVariable("OWLAGENTS_TEST_DATABASE"));

    internal static string ResolveDatabaseName(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return "OwlAgentsTests";
        var name = requested.Trim();
        return name.StartsWith("OwlAgentsTests", StringComparison.Ordinal) && name.Length <= 100 &&
               name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? name
            : throw new InvalidOperationException(
                "OWLAGENTS_TEST_DATABASE debe empezar por OwlAgentsTests y usar solo letras, digitos o '_'.");
    }

    public string ConnectionString { get; }
    public TestSqlConnectionFactory Factory { get; }

    private readonly string _masterConnectionString;

    public IntegrationDatabaseFixture()
    {
        const string server = @"(local)\SQLEXPRESS";
        _masterConnectionString =
            $"Server={server};Database=master;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=15";
        ConnectionString =
            $"Server={server};Database={DatabaseName};Integrated Security=True;TrustServerCertificate=True;Connect Timeout=15";
        Factory = new TestSqlConnectionFactory(ConnectionString);

        RecreateDatabase();
        RunMigrations();
    }

    private void RecreateDatabase()
    {
        SqlConnection.ClearAllPools();
        using var conn = new SqlConnection(_masterConnectionString);
        conn.Open();
        Exec(conn, $"""
            IF DB_ID('{DatabaseName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{DatabaseName}];
            END;
            CREATE DATABASE [{DatabaseName}];
            """);
    }


    // El schema autocontenido de OwlAgents crea desde cero la mitad de agentes; despues se ejecutan
    // its local SQL Server migrations in order.
    private void RunMigrations()
    {
        var databaseDir = DatabaseDir();
        var files = new[] { Path.Combine(databaseDir, "Schema.sql") }
            .Concat(Directory.GetFiles(Path.Combine(databaseDir, "Migrations"), "*.sql")
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal));

        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        foreach (var file in files)
        {
            foreach (var batch in SplitBatches(File.ReadAllText(file)))
                Exec(conn, batch);
            // Schema.sql deja el estado FINAL; las migs. 108-112 son anteriores a la 113 y leen los
            // lookups de prompt que esa borra, asi que se reponen antes de aplicarlas en orden.
            if (Path.GetFileName(file) == "Schema.sql") EnsureLegacyPromptLookups(conn);
        }

        // The public schema seeds only the built-in server. Add two synthetic
        // catalog entries so workspace tests can switch between configurations.
        Exec(conn, "INSERT INTO owl.Mcp (Name) VALUES (N'fixture-reader'), (N'fixture-writer');");
    }

    // owl.PromptType y las columnas owl.Prompt.PromptTypeID/AgentProviderID murieron en la mig. 113.
    // Schema.sql ya no las crea, pero las migs. 108-112 recrean la vista de cache leyendolas: en una
    // BD nueva hay que devolverles ese estado historico. La 113 las vuelve a quitar acto seguido.
    private static void EnsureLegacyPromptLookups(SqlConnection conn)
    {
        Exec(conn, """
            IF OBJECT_ID(N'owl.PromptType', N'U') IS NULL
            CREATE TABLE owl.PromptType (
                PromptTypeID INT IDENTITY(1,1) NOT NULL,
                Name         NVARCHAR(100)     NOT NULL,
                CONSTRAINT PK_PromptType PRIMARY KEY (PromptTypeID),
                CONSTRAINT UQ_PromptType_Name UNIQUE (Name)
            );
            """);
        Exec(conn, """
            IF COL_LENGTH(N'owl.Prompt', N'PromptTypeID') IS NULL
                ALTER TABLE owl.Prompt ADD PromptTypeID INT NULL;
            """);
        Exec(conn, """
            IF COL_LENGTH(N'owl.Prompt', N'AgentProviderID') IS NULL
                ALTER TABLE owl.Prompt ADD AgentProviderID INT NULL;
            """);
    }

    // Sube desde el assembly buscando el proyecto Database hermano dentro de API/.
    private static string DatabaseDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "OwlAgents.Database");
            if (File.Exists(Path.Combine(candidate, "Schema.sql")) &&
                Directory.Exists(Path.Combine(candidate, "Migrations")))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "No se encontro OwlAgents.Database subiendo desde " + AppContext.BaseDirectory);
    }

    // Parte un script en lotes por lineas 'GO' (como sqlcmd). SqlClient no entiende GO.
    private static IEnumerable<string> SplitBatches(string sql)
    {
        var sb = new StringBuilder();
        foreach (var line in sql.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                var batch = sb.ToString().Trim();
                if (batch.Length > 0) yield return batch;
                sb.Clear();
            }
            else
            {
                sb.Append(line).Append('\n');
            }
        }
        var tail = sb.ToString().Trim();
        if (tail.Length > 0) yield return tail;
    }

    private static void Exec(SqlConnection conn, string sql)
    {
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        // La BD se deja para inspeccion; se recrea en la proxima corrida. Solo limpiar pools.
        SqlConnection.ClearAllPools();
    }

    // Esquema base DEMO que las migraciones dan por hecho (no lo crean). Solo las tablas que tocan los
    // tests de integracion. Las migraciones 001-006 despues ALTERan/crean el resto (agentes, lookups)
    // y la 015 transfiere todo al schema owl (dbo.Repo se queda: catalogo compartido con OwlAgents).
    private const string BaseSchemaSql = """
        CREATE TABLE dbo.TicketStatus (
            TicketStatusID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TicketStatus PRIMARY KEY,
            Value          NVARCHAR(50)      NOT NULL
        );
        GO
        INSERT INTO dbo.TicketStatus (Value) VALUES
            (N'Pending_Plan'), (N'Pending_Code'), (N'Pending_Review'), (N'Complete');
        GO
        CREATE TABLE dbo.BranchType (
            BranchTypeID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_BranchType PRIMARY KEY,
            Name         NVARCHAR(50)      NOT NULL
        );
        GO
        INSERT INTO dbo.BranchType (Name) VALUES (N'feature'), (N'hotfix'), (N'bugfix');
        GO
        CREATE TABLE dbo.Ticket (
            TicketID       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Ticket PRIMARY KEY,
            Name           NVARCHAR(200)     NOT NULL,
            ExternalIssue      NVARCHAR(50)      NULL,
            IsDeleted      BIT               NOT NULL CONSTRAINT DF_Ticket_IsDeleted DEFAULT 0,
            Analysis       NVARCHAR(MAX)     NULL,
            SpecID         INT               NULL,
            CreateDate     DATETIME2(7)      NOT NULL CONSTRAINT DF_Ticket_CreateDate DEFAULT SYSUTCDATETIME(),
            BranchPath     NVARCHAR(300)     NULL,
            TicketStatusID INT               NULL CONSTRAINT FK_Ticket_TicketStatus REFERENCES dbo.TicketStatus (TicketStatusID),
            BranchTypeID   INT               NULL CONSTRAINT FK_Ticket_BranchType REFERENCES dbo.BranchType (BranchTypeID)
        );
        GO
        CREATE TABLE dbo.Spec (
            SpecID       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Spec PRIMARY KEY,
            Value        NVARCHAR(MAX) NOT NULL,
            CreateDate   DATETIME2(7) NOT NULL CONSTRAINT DF_Spec_CreateDate DEFAULT SYSUTCDATETIME(),
            ModifiedDate DATETIME2(7) NOT NULL CONSTRAINT DF_Spec_ModifiedDate DEFAULT SYSUTCDATETIME(),
            TicketID     INT NULL,
            SpecCode     NVARCHAR(100) NULL
        );
        GO
        CREATE TABLE dbo.JiraTicket (
            JiraTicketID           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_JiraTicket PRIMARY KEY,
            Name                   NVARCHAR(400) NOT NULL CONSTRAINT UQ_JiraTicket_Name UNIQUE,
            Description            NVARCHAR(MAX) NULL,
            Status                 NVARCHAR(200) NULL,
            Title                  NVARCHAR(50) NULL,
            JiraTicketStatusTypeID INT NOT NULL CONSTRAINT DF_JiraTicket_StatusType DEFAULT ((0)),
            AssigneeName           NVARCHAR(200) NULL,
            ExternalIssue              NVARCHAR(50) NULL,
            Comments               NVARCHAR(MAX) NULL,
            CommentsJson           NVARCHAR(MAX) NULL,
            MarkdownAttachments    NVARCHAR(MAX) NULL
        );
        GO
        CREATE TABLE dbo.Repo (
            RepoID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Repo PRIMARY KEY,
            Name   NVARCHAR(200)     NOT NULL
        );
        GO
        CREATE TABLE dbo.Skill (
            SkillID     INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Skill PRIMARY KEY,
            Name        NVARCHAR(200)     NOT NULL,
            Description NVARCHAR(MAX)     NULL
        );
        GO
        CREATE TABLE dbo.ReposTicket (
            TicketRepoID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ReposTicket PRIMARY KEY,
            TicketID     INT               NOT NULL CONSTRAINT FK_ReposTicket_Ticket REFERENCES dbo.Ticket (TicketID),
            RepoID       INT               NOT NULL CONSTRAINT FK_ReposTicket_Repo REFERENCES dbo.Repo (RepoID)
        );
        GO
        CREATE TABLE dbo.TicketSkill (
            TicketSkillID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TicketSkill PRIMARY KEY,
            TicketID      INT               NOT NULL CONSTRAINT FK_TicketSkill_Ticket REFERENCES dbo.Ticket (TicketID),
            SkillID       INT               NOT NULL CONSTRAINT FK_TicketSkill_Skill REFERENCES dbo.Skill (SkillID)
        );
        GO
        CREATE TABLE dbo.PromptType (
            PromptTypeID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PromptType PRIMARY KEY,
            Name         NVARCHAR(50)      NOT NULL
        );
        GO
        INSERT INTO dbo.PromptType (Name) VALUES (N'Plan'), (N'Code');
        GO
        CREATE TABLE dbo.Prompt (
            PromptID     INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Prompt PRIMARY KEY,
            PromptTypeID INT               NOT NULL CONSTRAINT FK_Prompt_PromptType REFERENCES dbo.PromptType (PromptTypeID),
            Value        NVARCHAR(MAX)     NOT NULL,
            ModifiedDate DATETIME2(7)      NOT NULL CONSTRAINT DF_Prompt_ModifiedDate DEFAULT SYSUTCDATETIME()
        );
        """;
}

// IAgentDbConnectionFactory de test: abre la BD dedicada sin pasar por IConfiguration.
public sealed class TestSqlConnectionFactory : IAgentDbConnectionFactory
{
    async Task<DbConnection> IAgentDbConnectionFactory.OpenAsync(CancellationToken ct) => await OpenAsync(ct);
    private readonly string _connectionString;
    public TestSqlConnectionFactory(string connectionString) => _connectionString = connectionString;

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }
}

[CollectionDefinition("Integration")]
public sealed class IntegrationCollection : ICollectionFixture<IntegrationDatabaseFixture>;
