using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using FluentValidation;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Validators;
using OwlAgents.Database.Datas.Agent;

namespace OwlAgents.Core.Business.Agent;

public sealed class AgentConfigBusiness(IAgentDbConnectionFactory factory, AgentConfigDatabase db)
{
    public async Task<GetAgentConfigsRs> GetAsync(GetAgentConfigsRq rq, CancellationToken ct = default)
    {
        await using var conn = await factory.OpenAsync(ct);
        return new GetAgentConfigsRs { Agents = await db.ListAsync(conn, ct) };
    }

    public async Task<AddAgentConfigRs> AddAsync(AddAgentConfigRq rq, CancellationToken ct = default)
    {
        rq.Name = rq.Name.Trim();
        rq.Description = NormalizeDescription(rq.Description);
        rq.DefaultThinking = NormalizeThinking(rq.DefaultThinking);
        rq.PromptIDs ??= [];
        await new AddAgentConfigRqValidator().ValidateAndThrowAsync(rq, ct);

        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureThinkingIsAllowedAsync(conn, tx, rq.LlmTypeID, rq.DefaultThinking, ct);

            foreach (var promptId in rq.PromptIDs)
            {
                if (!await db.PromptExistsAsync(conn, tx, promptId, ct))
                    throw new InvalidOperationException($"El prompt {promptId} no existe.");
            }

            var id = await db.InsertAsync(
                conn, tx, rq.LlmTypeID, rq.Name, rq.Description, rq.DefaultThinking, ct);
            foreach (var promptId in rq.PromptIDs)
                await db.InsertPromptAsync(conn, tx, id, promptId, ct);

            await tx.CommitAsync(ct);
            var created = await db.GetByIdAsync(conn, id, ct)
                ?? throw new InvalidOperationException("No se pudo leer el agente creado.");
            return new AddAgentConfigRs { Data = created };
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task UpdateAsync(UpdateAgentConfigRq rq, CancellationToken ct = default)
    {
        rq.Name = rq.Name.Trim();
        rq.Description = NormalizeDescription(rq.Description);
        rq.DefaultThinking = NormalizeThinking(rq.DefaultThinking);
        await new UpdateAgentConfigRqValidator().ValidateAndThrowAsync(rq, ct);

        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureThinkingIsAllowedAsync(conn, tx, rq.LlmTypeID, rq.DefaultThinking, ct);

            if (!await db.UpdateAsync(
                    conn, tx, rq.AgentConfigID, rq.LlmTypeID, rq.Name, rq.Description,
                    rq.DefaultThinking, ct))
                throw new InvalidOperationException("El agente especificado no existe.");

            await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<GetAgentPromptsRs> GetPromptsAsync(GetAgentPromptsRq rq, CancellationToken ct = default)
    {
        await new GetAgentPromptsRqValidator().ValidateAndThrowAsync(rq, ct);
        await using var conn = await factory.OpenAsync(ct);
        return new GetAgentPromptsRs { Prompts = await db.ListPromptsAsync(conn, rq.AgentID, ct) };
    }

    public async Task<AssignAgentPromptRs> AssignPromptAsync(AssignAgentPromptRq rq, CancellationToken ct = default)
    {
        await new AssignAgentPromptRqValidator().ValidateAndThrowAsync(rq, ct);
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await db.AgentExistsAsync(conn, tx, rq.AgentID, ct))
                throw new InvalidOperationException($"El agente {rq.AgentID} no existe.");
            if (!await db.PromptExistsAsync(conn, tx, rq.PromptID, ct))
                throw new InvalidOperationException($"El prompt {rq.PromptID} no existe.");
            if (await db.PromptAssignedAsync(conn, tx, rq.AgentID, rq.PromptID, ct))
                throw new InvalidOperationException("El prompt ya esta asignado al agente.");

            var id = await db.InsertPromptAsync(conn, tx, rq.AgentID, rq.PromptID, ct);
            await tx.CommitAsync(ct);
            var created = await db.GetPromptByIdAsync(conn, id, ct)
                ?? throw new InvalidOperationException("No se pudo leer la asignacion creada.");
            return new AssignAgentPromptRs { Data = created };
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task UnassignPromptAsync(UnassignAgentPromptRq rq, CancellationToken ct = default)
    {
        await new UnassignAgentPromptRqValidator().ValidateAndThrowAsync(rq, ct);
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await db.DeletePromptAsync(conn, tx, rq.AgentPromptID, ct))
                throw new InvalidOperationException("La asignacion de prompt no existe.");
            await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static string? NormalizeDescription(string? description)
        => string.IsNullOrWhiteSpace(description) ? null : description.Trim();

    private static string? NormalizeThinking(string? thinking)
        => string.IsNullOrWhiteSpace(thinking) ? null : thinking.Trim().ToLowerInvariant();

    /// <summary>
    /// Comprueba que el modelo existe y que admite el nivel de thinking que se quiere guardar.
    /// Guardar un nivel que el modelo no admite crearia una configuracion que nunca podria
    /// arrancar, que es justo el fallo que el arranque por nombre de agente viene a eliminar.
    /// Un modelo que no declara niveles no se valida aqui: decide el proveedor al arrancar.
    /// </summary>
    private async Task EnsureThinkingIsAllowedAsync(
        DbConnection conn,
        DbTransaction tx,
        int llmTypeId,
        string? thinking,
        CancellationToken ct)
    {
        var (exists, thinkingOptions) = await db.GetLlmTypeThinkingOptionsAsync(conn, tx, llmTypeId, ct);
        if (!exists)
            throw new InvalidOperationException($"LlmType {llmTypeId} no existe.");

        if (thinking is null || string.IsNullOrWhiteSpace(thinkingOptions))
            return;

        var allowed = thinkingOptions
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!allowed.Contains(thinking, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Nivel de thinking '{thinking}' no valido para el modelo {llmTypeId}. " +
                $"Admite: {string.Join(", ", allowed)}.");
        }
    }
}
