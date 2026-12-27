using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VPetLLM.Infrastructure.Configuration;
using VPetLLM.Infrastructure.Configuration.Configurations;
using VPetLLM.Infrastructure.Logging;
using ConfigurationManager = VPetLLM.Infrastructure.Configuration.ConfigurationManager;

namespace VPetLLM.PerfChecks;

/// <summary>仅使用临时库、临时配置目录和临时日志，不初始化 Setting 或扫描用户插件目录。</summary>
internal static class IdleChecks
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run()
    {
        var dir = Directory.CreateTempSubdirectory("vpetllm-idle-");
        try
        {
            CheckConfiguration(dir.FullName).GetAwaiter().GetResult();
            CheckStorage(dir.FullName);
            CheckMemoryLogging();
            CheckFileLogging(Path.Combine(dir.FullName, "events.log"));
            Console.WriteLine("idle: OK (JSON, SQLite, no targets, memory, sync/async file, shutdown)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"idle: FAILED {ex}");
            return 1;
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static async Task CheckConfiguration(string dir)
    {
        using var manager = new ConfigurationManager(dir);
        CheckNoTimer(manager);
        int saves = 0;
        manager.ConfigurationSaved += (_, _) => saves++;
        var proxy = manager.GetConfiguration<ProxyConfiguration>();
        await manager.SaveConfigurationAsync(proxy);
        // 小文件写入可能同步完成，回写缓存时不能仍持有 SaveAllAsync 的读锁。
        const int changes = 32;
        for (int i = 0; i < changes; i++)
        {
            proxy.Address = $"localhost:{4321 + i}";
            proxy.IsModified = true;
            await manager.SaveAllAsync();
        }
        await manager.SaveAllAsync();
        Require(!proxy.IsModified && saves == changes + 1, "explicit and dirty-only saves");
        using var reloaded = new ConfigurationManager(dir);
        Require(reloaded.GetConfiguration<ProxyConfiguration>().Address == proxy.Address, "JSON round trip");
    }

    private static void CheckStorage(string dir)
    {
        // Initialize 即使换了库，也会迁移用户文档下的插件配置。改为直接建表和注入临时连接。
        var path = Path.Combine(dir, "settings.db");
        var options = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        new SchemaManager().CreateSchema(connection);
        var storage = new SQLiteSettingStorage(dir, "idle");
        CheckNoTimer(storage);
        SetField(storage, "_databasePath", path);
        SetField(storage, "_backupManager", new BackupManager(path));
        SetField(storage, "_connection", connection);
        Require(storage.GetStorageLocation() == path && storage.GetConnection() == connection, "temporary SQLite storage");
        storage.Save(new { AiName = "first", Volume = 42 });
        storage.Save(new { AiName = "second", Volume = 42 });

        // 另开连接验证提交，不能依赖 Dispose 或后台定时器。
        using var reader = new SqliteConnection(options.ToString());
        reader.Open();
        using var command = reader.CreateCommand();
        command.CommandText = "SELECT value FROM settings_idle WHERE key='AiName'";
        Require((string?)command.ExecuteScalar() == "second", "instance setting committed");
        command.CommandText = "SELECT value FROM settings WHERE key='Volume'";
        Require((string?)command.ExecuteScalar() == "42", "shared setting committed");
        storage.Dispose();
        Require(!storage.IsAvailable(), "SQLite closed");
    }

    private static void CheckMemoryLogging()
    {
        var options = new LoggingConfiguration { MaxLogEntries = 2 };
        using var logger = new StructuredLogger(options);
        var context = new Probe();
        logger.LogInformation("no targets", context);
        Require(context.Reads == 0, "no context inspection without targets");
        CheckNoTimer(logger);

        options.Targets.Add(LogTarget.Memory);
        logger.LogDebug("below minimum", context);
        logger.LogInformation("expired");
        using (logger.BeginScope("outer"))
        using (logger.BeginScope("inner"))
            logger.LogWarning("retained", context);
        logger.LogError(new InvalidOperationException("test"), "last");
        var entries = logger.GetMemoryLogs().ToArray();
        Require(context.Reads == 1 && entries.Length == 2 && entries[0].Message == "retained" &&
                entries[0].Scopes.SequenceEqual(["outer", "inner"]) && entries[1].Scopes.Count == 0 &&
                entries[1].Context["ExceptionMessage"].Equals("test"), "memory limit, level, scopes, exception");
        logger.ClearMemoryLogs();
        Require(!logger.GetMemoryLogs().Any(), "clear memory");
        CheckNoTimer(logger);
    }

    private static void CheckFileLogging(string path)
    {
        var options = new LoggingConfiguration { Targets = [LogTarget.File], EnableAsyncLogging = false };
        using var logger = new StructuredLogger(options);
        SetField(logger, "_logFilePath", path);
        logger.LogInformation("0");
        Require(File.ReadAllLines(path).Length == 1, "synchronous file write");
        CheckNoTimer(logger);

        options.EnableAsyncLogging = true;
        // 超过一个 100 条批次，等到队列完全排空，验证再次启动和关停时的尾批。
        long idleTimers = Timer.ActiveCount;
        for (int i = 1; i <= 101; i++)
            logger.LogInformation(i.ToString());
        WaitForLines(path, 102);
        Require(Timer.ActiveCount <= idleTimers, "timer stopped after emptying queue");
        logger.LogInformation("102");
        WaitForLines(path, 103);
        for (int i = 103; i <= 306; i++)
            logger.LogInformation(i.ToString());
        logger.Dispose();
        logger.LogInformation("after dispose");
        var messages = File.ReadLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("Message").GetString());
        Require(messages.SequenceEqual(Enumerable.Range(0, 307).Select(i => i.ToString())), "ordered close, no dropped or duplicated logs");
    }

    private static void WaitForLines(string path, int count)
    {
        // 不占用写锁，否则会干扰被测日志写入。
        bool Complete()
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            for (int i = 0; i < count; i++)
                if (reader.ReadLine() is null)
                    return false;
            return true;
        }
        Require(SpinWait.SpinUntil(Complete, TimeSpan.FromSeconds(8)), $"expected {count} lines before dispose");
    }

    private static void SetField(object obj, string name, object value) =>
        obj.GetType().GetField(name, Fields)!.SetValue(obj, value);

    private static void CheckNoTimer(object obj) => Require(!obj.GetType().GetFields(Fields).Any(f =>
        f.GetValue(obj) is Timer), $"unexpected idle timer in {obj.GetType().Name}");

    private static void Require(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException(name);
    }

    private sealed class Probe
    {
        public int Reads;
        public int Value => ++Reads;
    }
}
