using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using FluentValidation;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Validators;
using OwlAgents.Database.Datas.Agent;

namespace OwlAgents.Core.Business.Agent;

/// <summary>
/// Presets de arranque de sesion (owl.AgentSessionConfig, mig. 111): agente obligatorio, prompt y
/// estado de ticket opcionales. La existencia de las tres referencias se valida aqui; la del estado
/// obligatoriamente, porque TicketStatusID no lleva FK (owl.TicketStatus es tabla de the issue tracker).
/// </summary>
public sealed class AgentSessionConfigBusiness(
    IAgentDbConnectionFactory factory,
    AgentSessionConfigDatabase db,
    AgentConfigDatabase agentDb)
{
    public async Task<GetAgentSessionConfigsRs> GetAsync(
        GetAgentSessionConfigsRq rq, CancellationToken ct = default)
    {
        await using var conn = await factory.OpenAsync(ct);
        return new GetAgentSessionConfigsRs { SessionConfigs = await db.ListAsync(conn, ct) };
    }

    public async Task<AddAgentSessionConfigRs> AddAsync(
        AddAgentSessionConfigRq rq, CancellationToken ct = default)
    {
        rq.Name = rq.Name.Trim();
        await new AddAgentSessionConfigRqValidator().ValidateAndThrowAsync(rq, ct);

        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureReferencesExistAsync(conn, tx, rq.AgentID, rq.PromptID, rq.TicketStatusID, ct);

            var id = await db.InsertAsync(
                conn, tx, rq.Name, rq.AgentID, rq.PromptID, rq.TicketStatusID, rq.IsDevSession, ct);

            await tx.CommitAsync(ct);
            var created = await db.GetByIdAsync(conn, id, ct)
                ?? throw new InvalidOperationException("No se pudo leer la configuracion de sesion creada.");
            return new AddAgentSessionConfigRs { Data = created };
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task UpdateAsync(UpdateAgentSessionConfigRq rq, CancellationToken ct = default)
    {
        rq.Name = rq.Name.Trim();
        await new UpdateAgentSessionConfigRqValidator().ValidateAndThrowAsync(rq, ct);

        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureReferencesExistAsync(conn, tx, rq.AgentID, rq.PromptID, rq.TicketStatusID, ct);

            if (!await db.UpdateAsync(
                    conn, tx, rq.AgentSessionConfigID, rq.Name, rq.AgentID, rq.PromptID,
                    rq.TicketStatusID, rq.IsDevSession, ct))
                throw new InvalidOperationException("La configuracion de sesion especificada no existe.");

            await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task DeleteAsync(DeleteAgentSessionConfigRq rq, CancellationToken ct = default)
    {
        await new DeleteAgentSessionConfigRqValidator().ValidateAndThrowAsync(rq, ct);

        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await db.DeleteAsync(conn, tx, rq.AgentSessionConfigID, ct))
                throw new InvalidOperationException("La configuracion de sesion especificada no existe.");
            await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx.Connection is not null)
                await tx.RollbackAsync(ct);
            throw;
        }
    }

    private async Task EnsureReferencesExistAsync(
        DbConnection conn,
        DbTransaction tx,
        int agentId,
        int? promptId,
        int? ticketStatusId,
        CancellationToken ct)
    {
        // Agent y Prompt tienen FK y el motor los rechazaria igual, pero el mensaje de la FK no dice
        // cual de los dos falta; el del preset si.
        if (!await agentDb.AgentExistsAsync(conn, tx, agentId, ct))
            throw new InvalidOperationException($"El agente {agentId} no existe.");

        if (promptId is int prompt && !await agentDb.PromptExistsAsync(conn, tx, prompt, ct))
            throw new InvalidOperationException($"El prompt {prompt} no existe.");

        // Este si es la unica comprobacion que hay: TicketStatusID no lleva FK.
        if (ticketStatusId is int status && !await db.TicketStatusExistsAsync(conn, tx, status, ct))
            throw new InvalidOperationException($"El estado de ticket {status} no existe.");
    }
}
