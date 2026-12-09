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
    private static readonly Regex NamePattern = new(
        "^[A-Za-z0-9_-]{1,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RevisionPattern = new(
        @"\.v(\d+)\.json$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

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

                summaries.Add(new McpProcedureSummary
                {
                    Name = procedure.Name,
                    Description = procedure.Description,
                    CreatedAt = procedure.CreatedAt,
                    UpdatedAt = procedure.UpdatedAt,
                    StepCount = procedure.Steps.Count,
                    WarningCount = procedure.Warnings.Count,
                    RevisionCount = RevisionIndexes(procedure.Name).Count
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

    public void Save(McpProcedure procedure)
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

        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (File.Exists(path))
            {
                try
                {
                    SaveRevisionSnapshot(procedure.Name, File.ReadAllText(path));
                }
                catch (Exception)
                {
                    // 版本快照失败不阻止保存最新流程。
                }
            }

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
                    // 临时文件清理失败不影响主文件。
                }
            }
        }
    }

    public bool Delete(string name)
    {
        ValidateName(name);
        var path = PathFor(name);
        var deleted = false;
        if (File.Exists(path))
        {
            File.Delete(path);
            deleted = true;
        }

        foreach (var revision in RevisionIndexes(name))
        {
            try
            {
                File.Delete(RevisionPath(name, revision));
            }
            catch (Exception)
            {
                // 单个版本删除失败不影响主文件删除结果。
            }
        }

        return deleted;
    }

    public int RevisionCount(string name) => RevisionIndexes(name).Count;

    /// <summary>offset=1 表示最近一版旧版本，offset=2 表示再前一版。</summary>
    public McpProcedure? LoadRevision(string name, int offset)
    {
        ValidateName(name);
        if (offset <= 0)
        {
            return null;
        }

        var revisions = RevisionIndexes(name);
        if (offset > revisions.Count)
        {
            return null;
        }

        var path = RevisionPath(name, revisions[offset - 1]);
        if (!File.Exists(path) || new FileInfo(path).Length > MaxFileBytes)
        {
            return null;
        }

        try
        {
            var procedure = JsonSerializer.Deserialize<McpProcedure>(
                File.ReadAllText(path),
                JsonOptions);
            return procedure is not null
                   && string.Equals(procedure.Name, name, StringComparison.Ordinal)
                ? procedure
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void SaveRevisionSnapshot(string name, string json)
    {
        var revisions = RevisionIndexes(name);
        var next = revisions.Count == 0 ? 1 : revisions.Max() + 1;
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(RevisionPath(name, next), json);

        // 只保留最近两版，避免目录无限增长。
        var all = RevisionIndexes(name);
        foreach (var revision in all.Skip(2))
        {
            try
            {
                File.Delete(RevisionPath(name, revision));
            }
            catch (Exception)
            {
            }
        }
    }

    private List<int> RevisionIndexes(string name)
    {
        var revisions = new List<int>();
        if (!Directory.Exists(DirectoryPath))
        {
            return revisions;
        }

        var prefix = name + ".v";
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, name + ".v*.json"))
        {
            var fileName = Path.GetFileName(path);
            if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = RevisionPattern.Match(fileName);
            if (match.Success
                && int.TryParse(match.Groups[1].Value, out var revision)
                && revision > 0)
            {
                revisions.Add(revision);
            }
        }

        revisions.Sort();
        revisions.Reverse();
        return revisions;
    }

    private string RevisionPath(string name, int revision) =>
        Path.Combine(DirectoryPath, name + ".v" + revision + ".json");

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
