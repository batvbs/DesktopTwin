using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopTwin.Services;

internal sealed class McpProcedureException : Exception
{
    public McpProcedureException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// 把操作流程保存为 %AppData%\DesktopTwin\procedures\&lt;name&gt;.json。
/// 文件名只允许字母、数字、下划线和短横线，避免路径穿越。
/// </summary>
internal sealed class McpProcedureStore
{
    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxSteps = 200;
    private const int MaxHistoryVersions = 2;
    private static readonly Regex NamePattern = new(
        @"^[A-Za-z0-9_-]{1,64}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public McpProcedureStore(string? directory = null)
    {
        DirectoryPath = directory
                        ?? Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "DesktopTwin",
                            "procedures");
    }

    public string DirectoryPath { get; }

    private string HistoryDirectoryPath => Path.Combine(DirectoryPath, "history");

    public IReadOnlyList<McpProcedureSummary> List()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return Array.Empty<McpProcedureSummary>();
        }

        var summaries = new List<McpProcedureSummary>();
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            try
            {
                if (new FileInfo(path).Length > MaxFileBytes)
                {
                    continue;
                }

                var procedure = JsonSerializer.Deserialize<McpProcedure>(
                    File.ReadAllText(path),
                    JsonOptions);
                if (procedure is null || !NamePattern.IsMatch(procedure.Name))
                {
                    continue;
                }

                // 列表里的名称必须能按文件名重新读取，否则 procedure_get 会失败。
                if (!string.Equals(
                        procedure.Name,
                        Path.GetFileNameWithoutExtension(path),
                        StringComparison.Ordinal)
                    || procedure.Steps is null
                    || procedure.Steps.Count > MaxSteps
                    || procedure.Steps.Any(step => step is null || step.Arguments is null))
                {
                    continue;
                }

                summaries.Add(new McpProcedureSummary
                {
                    Name = procedure.Name,
                    Description = procedure.Description,
                    CreatedAt = procedure.CreatedAt,
                    UpdatedAt = procedure.UpdatedAt,
                    StepCount = procedure.Steps.Count,
                    WarningCount = procedure.Warnings?.Count ?? 0
                });
            }
            catch (Exception)
            {
                // 损坏或手改坏的文件不影响其他流程列表。
            }
        }

        return summaries
            .OrderByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .ToList();
    }

    public McpProcedure? Load(string name)
    {
        ValidateName(name);
        var path = PathFor(name);
        if (!File.Exists(path))
        {
            return null;
        }

        return LoadFromPath(name, path);
    }

    public McpProcedure LoadVersion(string name, int version)
    {
        ValidateName(name);
        if (version < 0)
        {
            throw new McpProcedureException(
                "procedure_version_not_found",
                "流程版本号不能为负数。");
        }

        if (version == 0)
        {
            return LoadOrThrow(name);
        }

        var history = ListHistoryFiles(name);
        if (version > history.Count)
        {
            throw new McpProcedureException(
                "procedure_version_not_found",
                $"找不到流程 {name} 的第 {version} 个历史版本（最多保留 {MaxHistoryVersions} 个历史版本）。");
        }

        return LoadFromPath(name, history[version - 1]);
    }

    public IReadOnlyList<McpProcedureVersionInfo> ListVersions(string name)
    {
        ValidateName(name);
        var versions = new List<McpProcedureVersionInfo>();
        var current = Load(name);
        if (current is not null)
        {
            versions.Add(BuildVersionInfo(current, version: 0, isCurrent: true));
        }

        var history = ListHistoryFiles(name);
        var index = 0;
        foreach (var path in history)
        {
            index++;
            try
            {
                var procedure = LoadFromPath(name, path);
                versions.Add(BuildVersionInfo(procedure, index, isCurrent: false));
            }
            catch (McpProcedureException)
            {
                // 损坏的历史版本不阻断其他版本查看。
            }
        }

        return versions;
    }

    public McpProcedure RestoreVersion(string name, int version)
    {
        ValidateName(name);
        if (version <= 0)
        {
            throw new McpProcedureException(
                "procedure_version_not_found",
                "恢复历史版本需要 version > 0。");
        }

        var history = ListHistoryFiles(name);
        if (version > history.Count)
        {
            throw new McpProcedureException(
                "procedure_version_not_found",
                $"找不到流程 {name} 的第 {version} 个历史版本。");
        }

        var selectedPath = history[version - 1];
        var restored = LoadFromPath(name, selectedPath);
        var currentPath = PathFor(name);
        if (File.Exists(currentPath))
        {
            try
            {
                Load(name);
                ArchiveCurrentFile(name, currentPath);
            }
            catch (McpProcedureException)
            {
                // 当前文件已损坏时不归档，直接用历史版本覆盖。
            }
        }

        try
        {
            File.Delete(selectedPath);
        }
        catch (Exception)
        {
            // 删除旧副本失败不影响已恢复的主文件。
        }

        restored.UpdatedAt = DateTimeOffset.UtcNow;
        WriteProcedureFile(currentPath, restored);
        PruneHistory(name);
        return restored;
    }

    private static McpProcedureVersionInfo BuildVersionInfo(
        McpProcedure procedure,
        int version,
        bool isCurrent) =>
        new()
        {
            Version = version,
            IsCurrent = isCurrent,
            UpdatedAt = procedure.UpdatedAt,
            StepCount = procedure.Steps.Count,
            WarningCount = procedure.Warnings?.Count ?? 0,
            Description = procedure.Description
        };

    private static McpProcedure LoadFromPath(string name, string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程文件超过 {MaxFileBytes} 字节限制。");
        }

        try
        {
            var procedure = JsonSerializer.Deserialize<McpProcedure>(
                File.ReadAllText(path),
                JsonOptions);
            if (procedure is null)
            {
                throw new McpProcedureException(
                    "procedure_invalid",
                    "流程文件内容为空或格式无效。");
            }

            if (!string.Equals(procedure.Name, name, StringComparison.Ordinal))
            {
                throw new McpProcedureException(
                    "procedure_invalid",
                    "流程文件中的名称与文件名不一致。");
            }

            // 手改或损坏的文件可能包含 null 步骤/参数或超出上限的步骤数；
            // 在回放前拒绝，避免遍历时出现空引用或长时间循环。
            if (procedure.Steps is null
                || procedure.Steps.Any(step => step is null || step.Arguments is null))
            {
                throw new McpProcedureException(
                    "procedure_invalid",
                    "流程文件包含无效步骤。");
            }

            if (procedure.Warnings is null)
            {
                procedure.Warnings = new List<string>();
            }

            if (procedure.Steps.Count > MaxSteps)
            {
                throw new McpProcedureException(
                    "procedure_too_large",
                    $"流程步骤超过 {MaxSteps} 步限制。");
            }

            return procedure;
        }
        catch (JsonException exception)
        {
            throw new McpProcedureException(
                "procedure_invalid",
                "流程文件不是有效 JSON：" + exception.Message);
        }
    }

    public McpProcedure LoadOrThrow(string name) =>
        Load(name) ?? throw new McpProcedureException(
            "procedure_not_found",
            $"找不到流程：{name}");

    private List<string> ListHistoryFiles(string name)
    {
        if (!Directory.Exists(HistoryDirectoryPath))
        {
            return new List<string>();
        }

        return Directory.EnumerateFiles(HistoryDirectoryPath, name + ".*.json")
            .OrderByDescending(path => new FileInfo(path).LastWriteTimeUtc)
            .ThenByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();
    }

    private void ArchiveCurrentFile(string name, string currentPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(currentPath);
            if (bytes.Length == 0 || bytes.Length > MaxFileBytes)
            {
                return;
            }

            Directory.CreateDirectory(HistoryDirectoryPath);
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var path = Path.Combine(
                HistoryDirectoryPath,
                name + "." + stamp + "." + Guid.NewGuid().ToString("N")[..8] + ".json");
            File.WriteAllBytes(path, bytes);
            PruneHistory(name);
        }
        catch (Exception)
        {
            // 历史版本归档是尽力而为，不阻断当前流程保存。
        }
    }

    private void PruneHistory(string name)
    {
        try
        {
            var history = ListHistoryFiles(name);
            for (var index = MaxHistoryVersions; index < history.Count; index++)
            {
                try
                {
                    File.Delete(history[index]);
                }
                catch (Exception)
                {
                    // 单个旧版本清理失败不影响主流程。
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private void WriteProcedureFile(string path, McpProcedure procedure)
    {
        var json = JsonSerializer.Serialize(procedure, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程序列化后超过 {MaxFileBytes} 字节限制。");
        }

        Directory.CreateDirectory(DirectoryPath);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public void Save(McpProcedure procedure, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        ValidateName(procedure.Name);
        if (procedure.Steps.Count > MaxSteps)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程最多 {MaxSteps} 步，当前 {procedure.Steps.Count} 步。");
        }

        var now = DateTimeOffset.UtcNow;
        if (procedure.CreatedAt == default)
        {
            procedure.CreatedAt = now;
        }

        procedure.UpdatedAt = now;
        Directory.CreateDirectory(DirectoryPath);
        var path = PathFor(procedure.Name);
        var json = JsonSerializer.Serialize(procedure, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            throw new McpProcedureException(
                "procedure_too_large",
                $"流程序列化后超过 {MaxFileBytes} 字节限制。");
        }

        if (!overwrite && File.Exists(path))
        {
            throw new McpProcedureException(
                "procedure_exists",
                $"流程已存在：{procedure.Name}。传 overwrite=true 覆盖。");
        }

        if (overwrite && File.Exists(path))
        {
            ArchiveCurrentFile(procedure.Name, path);
        }

        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, json);
            if (!overwrite && File.Exists(path))
            {
                throw new McpProcedureException(
                    "procedure_exists",
                    $"流程已存在：{procedure.Name}。传 overwrite=true 覆盖。");
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception)
                {
                    // 临时文件清理失败不影响主文件。
                }
            }
        }
    }

    public bool Delete(string name, bool force = false)
    {
        ValidateName(name);
        var path = PathFor(name);
        if (!File.Exists(path))
        {
            return false;
        }

        if (!force)
        {
            // 与读取使用同一套校验：内容损坏、名称不一致或超限的文件不能
            // 通过普通删除悄悄清掉，需要显式 force。
            if (Load(name) is null)
            {
                return false;
            }
        }

        File.Delete(path);
        foreach (var historyPath in ListHistoryFiles(name))
        {
            try
            {
                File.Delete(historyPath);
            }
            catch (Exception)
            {
                // 历史版本清理失败不影响主删除结果。
            }
        }

        return true;
    }

    public bool Exists(string name)
    {
        ValidateName(name);
        return File.Exists(PathFor(name));
    }

    private string PathFor(string name) =>
        Path.Combine(DirectoryPath, name + ".json");

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !NamePattern.IsMatch(name))
        {
            throw new McpProcedureException(
                "invalid_procedure_name",
                "流程名称只能包含字母、数字、下划线和短横线，长度 1–64。");
        }
    }
}
