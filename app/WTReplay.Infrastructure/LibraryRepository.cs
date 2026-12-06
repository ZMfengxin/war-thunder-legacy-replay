using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed class LibraryRepository
{
    private readonly string connectionString;

    public LibraryRepository(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            DefaultTimeout = 8
        }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS replays (
                id TEXT PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS clients (
                id TEXT PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS jobs (
                id TEXT PRIMARY KEY, storage_root TEXT NOT NULL COLLATE NOCASE, build_key TEXT NOT NULL,
                created_at TEXT NOT NULL, data TEXT NOT NULL, checkpoint TEXT,
                UNIQUE(storage_root, build_key)
            );
            CREATE TABLE IF NOT EXISTS settings (
                name TEXT PRIMARY KEY, value TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    public string DatabasePath { get; }

    public IReadOnlyList<ReplayEntry> GetReplays() =>
        ReadList<ReplayEntry>("SELECT data FROM replays ORDER BY path COLLATE NOCASE");

    public IReadOnlyList<InstalledClient> GetClients() =>
        ReadList<InstalledClient>("SELECT data FROM clients ORDER BY path COLLATE NOCASE");

    public IReadOnlyList<DownloadJob> GetJobs()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT storage_root,data,checkpoint FROM jobs ORDER BY created_at DESC,id");
        using var reader = command.ExecuteReader();
        var jobs = new List<DownloadJob>();
        while (reader.Read()) jobs.Add(ReadSavedJob(reader).Job);
        return jobs;
    }

    public string? GetSetting(string name)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT value FROM settings WHERE name = $name", ("$name", name));
        return command.ExecuteScalar() as string;
    }

    public void SetSetting(string name, string? value)
    {
        using var connection = Open();
        const string write = "INSERT INTO settings(name,value) VALUES($name,$value) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
        using var command = value is null
            ? Command(connection, null, "DELETE FROM settings WHERE name=$name", ("$name", name))
            : Command(connection, null, write, ("$name", name), ("$value", value));
        command.ExecuteNonQuery();
    }

    public void UpsertReplays(IEnumerable<ReplayEntry> entries)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var entry in entries)
        {
            using var command = Command(connection, transaction, """
                INSERT INTO replays(id,path,data) VALUES($id,$path,$data)
                ON CONFLICT DO UPDATE SET id=excluded.id,path=excluded.path,data=excluded.data
                """, ("$id", entry.Id), ("$path", entry.Path), ("$data", JsonSerializer.Serialize(entry)));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void RemoveReplay(string id)
    {
        using var connection = Open();
        using var command = Command(connection, null, "DELETE FROM replays WHERE id=$id", ("$id", id));
        command.ExecuteNonQuery();
    }

    public void UpsertClient(InstalledClient client)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        // A discovery result from another window may predate the uninstall's directory move.
        if (Directory.Exists(client.Path)) WriteClient(connection, transaction, client);
        transaction.Commit();
    }

    public void RemoveClient(string id)
    {
        using var connection = Open();
        using var command = Command(connection, null, "DELETE FROM clients WHERE id=$id", ("$id", id));
        command.ExecuteNonQuery();
    }

    public int ImportLegacyClients(string xmlPath, ReplayService service)
    {
        string key = "legacyClients:" + Path.GetFullPath(xmlPath);
        if (GetSetting(key) is not null || !File.Exists(xmlPath))
            return 0;
        using var reader = XmlReader.Create(xmlPath, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 1024 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != "clients" || (string?)root.Attribute("version") != "1")
            throw new InvalidDataException("无法读取旧版客户端登记。");
        var clients = new List<InstalledClient>();
        foreach (var directory in root.Elements("directory"))
        {
            try { clients.Add(service.InspectClient(directory.Value)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var client in clients)
            WriteClient(connection, transaction, client);
        using var mark = Command(connection, transaction, "INSERT OR IGNORE INTO settings VALUES($name,'1')", ("$name", key));
        mark.ExecuteNonQuery();
        transaction.Commit();
        return clients.Count;
    }

    internal DownloadJob Enqueue(BuildSpec build, string root)
    {
        string key = string.Join('/', build.Id, build.ProgramManifest, build.ResourceManifest, build.Profile);
        var now = DateTimeOffset.UtcNow;
        var job = new DownloadJob
        {
            Id = Guid.NewGuid().ToString("N"),
            Build = build,
            StorageRoot = root,
            Stage = DownloadStage.Queued,
            Message = "等待准备",
            CreatedAt = now,
            UpdatedAt = now
        };
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var write = Command(connection, transaction, """
            INSERT OR IGNORE INTO jobs(id,storage_root,build_key,created_at,data)
            VALUES($id,$root,$key,$created,$data)
            """, ("$id", job.Id), ("$root", root), ("$key", key), ("$created", now.ToString("O")),
            ("$data", JsonSerializer.Serialize(job)));
        write.ExecuteNonQuery();
        using var read = Command(connection, transaction,
            "SELECT storage_root,data,checkpoint FROM jobs WHERE storage_root=$root AND build_key=$key", ("$root", root), ("$key", key));
        SavedJob saved;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("无法读取刚加入队列的任务。");
            saved = ReadSavedJob(reader);
        }
        if (saved.Checkpoint.DeletionRequested)
            throw new IOException("此任务正在删除或有待清理内容，请先完成删除再安装。");
        if (saved.Checkpoint.UninstallPending)
            throw new IOException("上次卸载尚待核对，请重新打开播放器后再安装此版本。");
        if (saved.IsLegacyAutomaticReinstall || saved.Job.Stage is DownloadStage.Failed or DownloadStage.Cancelled or DownloadStage.Uninstalled)
        {
            saved = saved.QueueForRetry();
            WriteJob(connection, transaction, saved.Job, saved.Checkpoint);
        }
        transaction.Commit();
        return saved.Job;
    }

    internal IReadOnlyList<SavedJob> ReadQueue(string? storageRoot = null)
    {
        using var connection = Open();
        using var command = storageRoot is null
            ? Command(connection, null, "SELECT storage_root,data,checkpoint FROM jobs ORDER BY created_at,id")
            : Command(connection, null,
                "SELECT storage_root,data,checkpoint FROM jobs WHERE storage_root=$root ORDER BY created_at,id",
                ("$root", storageRoot));
        using var reader = command.ExecuteReader();
        var entries = new List<SavedJob>();
        while (reader.Read())
            entries.Add(ReadSavedJob(reader));
        return entries;
    }

    internal SavedJob? GetSavedJob(string id)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT storage_root,data,checkpoint FROM jobs WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSavedJob(reader) : null;
    }

    private static SavedJob ReadSavedJob(SqliteDataReader reader)
    {
        var job = ReadJob(reader);
        var checkpoint = reader.IsDBNull(2) ? new JobCheckpoint() : JsonSerializer.Deserialize<JobCheckpoint>(reader.GetString(2))!;
        return new(job.StorageRoot, job with
        {
            CancellationRequested = checkpoint.CancellationRequested,
            HasPendingSteamTransfer = checkpoint.Pending is not null,
            HistoryHidden = checkpoint.HistoryHidden,
            PauseRequested = checkpoint.PauseRequested,
            DeletionRequested = checkpoint.DeletionRequested,
            DeletionRemainingPaths = checkpoint.DeletionRemainingPaths
        }, checkpoint);
    }

    public IReadOnlyList<DownloadJob> GetJobsWithUnusableClients() => ReadQueue()
        .Where(item => item.Job.Directory is not null && (item.Job.Stage == DownloadStage.Failed || item.Checkpoint.RequiresRepair))
        .Select(item => item.Job).ToArray();

    private static DownloadJob ReadJob(SqliteDataReader reader) =>
        JsonSerializer.Deserialize<DownloadJob>(reader.GetString(1))! with { StorageRoot = reader.GetString(0) };

    internal void SaveJob(DownloadJob job, JobCheckpoint checkpoint, InstalledClient? client = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        WriteJob(connection, transaction, job, checkpoint);
        if (client is not null)
            WriteClient(connection, transaction, client);
        transaction.Commit();
    }

    internal void SaveUninstalledJob(DownloadJob job, JobCheckpoint checkpoint, string directory)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        WriteJob(connection, transaction, job, checkpoint);
        using var remove = Command(connection, transaction, "DELETE FROM clients WHERE path=$path", ("$path", directory));
        remove.ExecuteNonQuery();
        transaction.Commit();
    }

    internal void DeleteJob(string id, string installation)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var removeClient = Command(connection, transaction, "DELETE FROM clients WHERE path=$path COLLATE NOCASE", ("$path", installation));
        removeClient.ExecuteNonQuery();
        using var removeJob = Command(connection, transaction, "DELETE FROM jobs WHERE id=$id", ("$id", id));
        removeJob.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void WriteJob(SqliteConnection connection, SqliteTransaction transaction, DownloadJob job, JobCheckpoint checkpoint)
    {
        using var command = Command(connection, transaction,
            "UPDATE jobs SET data=$data,checkpoint=$checkpoint WHERE id=$id",
            ("$data", JsonSerializer.Serialize(job)), ("$checkpoint", JsonSerializer.Serialize(checkpoint)), ("$id", job.Id));
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private IReadOnlyList<T> ReadList<T>(string query)
    {
        using var connection = Open();
        using var command = Command(connection, null, query);
        using var reader = command.ExecuteReader();
        var results = new List<T>();
        while (reader.Read())
            results.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return results;
    }

    private static void WriteClient(SqliteConnection connection, SqliteTransaction? transaction, InstalledClient client)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO clients(id,path,data) VALUES($id,$path,$data)
            ON CONFLICT DO UPDATE SET id=excluded.id,path=excluded.path,data=excluded.data
            """, ("$id", client.Id), ("$path", client.Path), ("$data", JsonSerializer.Serialize(client)));
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
