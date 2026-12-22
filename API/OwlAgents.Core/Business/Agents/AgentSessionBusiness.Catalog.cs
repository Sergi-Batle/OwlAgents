using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Validators;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Agents.Todos;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

public sealed partial class AgentSessionBusiness
{
    public async Task<GetAgentWorkspacesRs> GetWorkspacesAsync(bool includeDisabled = false,
        CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetAgentWorkspacesRs
        {
            Workspaces = await _workspaces.ListAsync(conn, includeDisabled, ct)
        };
    }

    public async Task<GetMcpsRs> GetMcpsAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetMcpsRs { Mcps = await _workspaces.ListMcpsAsync(conn, ct) };
    }

    public async Task<CreateAgentWorkspaceRs> CreateWorkspaceAsync(CreateAgentWorkspaceRq rq,
        CancellationToken ct = default)
    {
        var (name, rootPath) = NormalizeWorkspace(rq.Name, rq.RootPath);
        var mcpIds = NormalizeMcpIds(rq.McpIds);

        var workspace = new AgentWorkspaceData
        {
            WorkspaceId = Guid.NewGuid().ToString("N"),
            Name = name,
            RootPath = rootPath,
            MaxConcurrentSessions = 0,
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow
        };

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _workspaces.InsertAsync(conn, tx, workspace, ct);
            await _workspaces.ReplaceMcpsAsync(conn, tx, workspace.WorkspaceId, mcpIds, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        workspace.McpIds = mcpIds;
        return new CreateAgentWorkspaceRs { Data = workspace };
    }

    public async Task<UpdateAgentWorkspaceRs> UpdateWorkspaceAsync(string workspaceId,
        UpdateAgentWorkspaceRq rq, CancellationToken ct = default)
    {
        workspaceId = NormalizeWorkspaceId(workspaceId);
        var (name, rootPath) = NormalizeWorkspace(rq.Name, rq.RootPath);
        var mcpIds = NormalizeMcpIds(rq.McpIds);

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await _workspaces.UpdateAsync(conn, tx, workspaceId, name, rootPath, ct))
                throw new InvalidOperationException("El proyecto no existe.");
            await _workspaces.ReplaceMcpsAsync(conn, tx, workspaceId, mcpIds, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        var updated = await _workspaces.GetByIdAsync(conn, workspaceId, ct)
            ?? throw new InvalidOperationException("El proyecto no existe tras actualizarlo.");
        return new UpdateAgentWorkspaceRs { Data = updated };
    }

    public async Task DeleteWorkspaceAsync(string workspaceId, CancellationToken ct = default)
    {
        workspaceId = NormalizeWorkspaceId(workspaceId);
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (await _workspaces.HasSessionsAsync(conn, tx, workspaceId, ct))
                throw new InvalidOperationException(
                    "No se puede borrar el proyecto porque tiene sesiones asociadas.");
            await _workspaces.DeleteMcpsAsync(conn, tx, workspaceId, ct);
            if (!await _workspaces.DeleteAsync(conn, tx, workspaceId, ct))
                throw new InvalidOperationException("El proyecto no existe.");
            await tx.CommitAsync(ct);
        }
        catch (DbException ex) when (AgentDbErrors.IsReferenceViolation(ex))
        {
            await tx.RollbackAsync(ct);
            throw new InvalidOperationException(
                "No se puede borrar el proyecto porque tiene sesiones asociadas.", ex);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static string NormalizeWorkspaceId(string? workspaceId)
    {
        var normalized = (workspaceId ?? "").Trim();
        if (normalized.Length == 0) throw new InvalidOperationException("WorkspaceId es obligatorio.");
        if (normalized.Length > 50)
            throw new InvalidOperationException("WorkspaceId no puede superar 50 caracteres.");
        return normalized;
    }

    private static List<int> NormalizeMcpIds(IEnumerable<int>? mcpIds)
    {
        var normalized = (mcpIds ?? []).Distinct().OrderBy(id => id).ToList();
        if (normalized.Any(id => id <= 0))
            throw new InvalidOperationException("Los identificadores MCP deben ser positivos.");
        return normalized;
    }

    private static (string Name, string RootPath) NormalizeWorkspace(string? valueName, string? valueRootPath)
    {
        var name = (valueName ?? "").Trim();
        var rootPath = (valueRootPath ?? "").Trim();

        if (name.Length == 0) throw new InvalidOperationException("Name es obligatorio.");
        if (rootPath.Length == 0) throw new InvalidOperationException("RootPath es obligatorio.");
        if (name.Length > 200) throw new InvalidOperationException("Name no puede superar 200 caracteres.");
        if (rootPath.Length > 500)
            throw new InvalidOperationException("RootPath no puede superar 500 caracteres.");

        try
        {
            if (!Path.IsPathFullyQualified(rootPath))
                throw new InvalidOperationException("RootPath debe ser una ruta absoluta.");
            rootPath = Path.GetFullPath(rootPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("RootPath no es una ruta valida.", ex);
        }

        if (rootPath.Length > 500)
            throw new InvalidOperationException("RootPath no puede superar 500 caracteres.");
        return (name, rootPath);
    }

    private static string? Trimmed(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FirstLine(string? value)
    {
        var trimmed = Trimmed(value);
        if (trimmed is null) return null;
        var line = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(line) ? null : line;
    }

    private static string? FirstUserText(IReadOnlyList<NativeSessionTranscriptItem> transcript)
    {
        foreach (var item in transcript)
        {
            if (!string.Equals(item.Role, "user", StringComparison.OrdinalIgnoreCase)) continue;
            var text = FirstLine(item.Text);
            if (text is not null) return text;
        }
        return null;
    }

    private static string? SerializeMetadata(Dictionary<string, string>? metadata)
        => metadata is null || metadata.Count == 0
            ? null
            : System.Text.Json.JsonSerializer.Serialize(metadata);

    public async Task<GetAgentProvidersRs> GetAgentProvidersAsync(GetAgentProvidersRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetAgentProvidersRs { AgentProviders = await _lookups.ListAgentProviderTypesAsync(conn, ct) };
    }

    public async Task<GetLlmTypesRs> GetLlmTypesAsync(GetLlmTypesRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetLlmTypesRs { LlmTypes = await _lookups.ListLlmTypesAsync(conn, rq.AgentProviderTypeID, ct) };
    }

    // Un modelo suelto del catalogo. Lo usa the issue tracker (por HTTP) para resolver proveedor y thinking del
    // ticket antes de pedir el arranque.
    public async Task<BaseTypes.Entities.Lookup.LlmTypeData?> GetLlmTypeAsync(int llmTypeId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return await _lookups.GetLlmTypeByIdAsync(conn, llmTypeId, ct);
    }

    // Catalogo owl.TicketStatus en solo lectura: lo consumen los presets de sesion (mig. 111) para
    // ofrecer las fases de ticket. La tabla es de the issue tracker y desde aqui no se escribe nunca.
    public async Task<GetTicketStatusesRs> GetTicketStatusesAsync(
        GetTicketStatusesRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetTicketStatusesRs { TicketStatuses = await _lookups.ListTicketStatusesAsync(conn, ct) };
    }

    public async Task<GetSkillsRs> GetSkillsAsync(GetSkillsRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetSkillsRs { Skills = await _lookups.ListSkillsAsync(conn, ct) };
    }

    // Una skill con su markdown. Devuelve Skill = null si el ID no existe: el cliente lo pinta como
    // "skill no encontrada" en vez de recibir un 500.
    public async Task<GetSkillRs> GetSkillAsync(GetSkillRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetSkillRs { Skill = await _lookups.GetSkillAsync(conn, rq.SkillID, ct) };
    }

    // Edita Description + Value de una skill. Name no entra: es la identidad de la fila y la de las
    // carpetas del vault, que esta API no escribe (eso lo hace owl_skill_write del MCP the issue tracker).
    public async Task UpdateSkillAsync(UpdateSkillRq rq, CancellationToken ct = default)
    {
        rq.Description = string.IsNullOrWhiteSpace(rq.Description) ? null : rq.Description.Trim();
        rq.Value = string.IsNullOrWhiteSpace(rq.Value) ? null : rq.Value;
        new UpdateSkillRqValidator().ValidateAndThrow(rq);

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var affected = await _lookups.UpdateSkillAsync(conn, tx, rq.SkillID, rq.Description, rq.Value, ct);
            if (affected == 0)
                throw new InvalidOperationException("No existe la skill indicada.");

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Refresca owl.LlmType con los modelos que devuelven los CLI de cada proveedor. El descubrimiento
    /// corre en el CLIENTE (OwlDesktop ejecuta claude/codex/pi/grok en la maquina del usuario, con sus
    /// credenciales, igual que git): aqui solo se persiste. Upsert por (proveedor, ModelId).
    /// <para>
    /// El catalogo queda <b>espejo del CLI</b>: los modelos nuevos se insertan, los que ya estaban se
    /// mantienen (Name/ThinkingOptions actualizados) y los que el CLI ya no devuelve se borran. El
    /// borrado va <b>por proveedor y solo si ese proveedor trajo modelos</b>: un CLI que falla manda
    /// la lista vacia y su catalogo no se toca, en vez de vaciarse entero. Un modelo referenciado por
    /// owl.Agent o por una sesion historica (owl.AgentSession) nunca se borra: se cuenta en KeptInUse.
    /// </para>
    /// Un ProviderKey desconocido no crea proveedor: se devuelve en UnknownProviders.
    /// </summary>
    public async Task<SyncLlmTypesRs> SyncLlmTypesAsync(SyncLlmTypesRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        var providers = await _lookups.ListAgentProviderTypesAsync(conn, ct);
        var byKey = providers.ToDictionary(p => p.ProviderKey.Trim(), StringComparer.OrdinalIgnoreCase);

        var rs = new SyncLlmTypesRs();
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // ModelIds validos por proveedor: es la lista contra la que se decide que sobra en DB.
            var keepByProvider = new Dictionary<int, List<string>>();
            foreach (var model in rq.Models)
            {
                var providerKey = (model.ProviderKey ?? "").Trim();
                var modelId = (model.ModelId ?? "").Trim();
                if (providerKey.Length == 0 || modelId.Length == 0) continue;
                if (!byKey.TryGetValue(providerKey, out var provider))
                {
                    if (!rs.UnknownProviders.Contains(providerKey, StringComparer.OrdinalIgnoreCase))
                        rs.UnknownProviders.Add(providerKey);
                    continue;
                }
                // El mismo modelId repetido en el payload solo cuenta una vez.
                if (!seen.Add($"{provider.AgentProviderTypeID}|{modelId}")) continue;

                var name = string.IsNullOrWhiteSpace(model.Name) ? modelId : model.Name.Trim();
                var thinking = string.IsNullOrWhiteSpace(model.ThinkingOptions) ? null : model.ThinkingOptions!.Trim();
                if (await _lookups.UpsertLlmTypeAsync(conn, tx, provider.AgentProviderTypeID, modelId, name, thinking, ct))
                    rs.Inserted++;
                else
                    rs.Updated++;

                if (!keepByProvider.TryGetValue(provider.AgentProviderTypeID, out var keep))
                    keepByProvider[provider.AgentProviderTypeID] = keep = [];
                keep.Add(modelId);
            }

            // Espejo del CLI: fuera lo que ese proveedor ya no lista. Solo se recorren los
            // proveedores que trajeron modelos, asi un CLI caido no vacia su catalogo.
            foreach (var (providerId, keep) in keepByProvider)
            {
                var (deleted, inUse) = await _lookups.DeleteMissingLlmTypesAsync(conn, tx, providerId, keep, ct);
                rs.Deleted += deleted;
                rs.KeptInUse += inUse;
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        rs.LlmTypes = await _lookups.ListLlmTypesAsync(conn, null, ct);
        return rs;
    }
}
