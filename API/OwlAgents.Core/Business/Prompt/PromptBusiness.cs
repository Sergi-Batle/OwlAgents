using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using FluentValidation;
using OwlAgents.BaseTypes.Entities.Prompt;
using OwlAgents.Contracts.Prompts;
using OwlAgents.Contracts.Validators;
using OwlAgents.Database.Datas.Prompt;

namespace OwlAgents.Core.Business.Prompt;

// Logica de negocio de prompts. Abre la transaccion (regla DEMO: la tx empieza en Business) y
// orquesta PromptDatabase. Normaliza y valida cada peticion.
public sealed class PromptBusiness
{
    private readonly IAgentDbConnectionFactory _factory;
    private readonly PromptDatabase _db;

    public PromptBusiness(IAgentDbConnectionFactory factory, PromptDatabase db)
    {
        _factory = factory;
        _db = db;
    }

    public async Task<GetPromptsRs> GetPromptsAsync(GetPromptsRq rq, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return new GetPromptsRs { Prompts = await _db.ListAsync(conn, ct) };
    }

    // Un prompt suelto por id. Lo usa the issue tracker para componer el prompt de un ticket ({{TASK}}) antes de
    // pedir el arranque de la sesion.
    public async Task<PromptData?> GetPromptAsync(int promptId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        return await _db.GetByIdAsync(conn, promptId, ct);
    }

    public async Task<AddPromptRs> AddPromptAsync(AddPromptRq rq, CancellationToken ct = default)
    {
        rq.Value = (rq.Value ?? "").Trim();
        rq.Name = (rq.Name ?? "").Trim();
        new AddPromptRqValidator().ValidateAndThrow(rq);

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var promptId = await _db.InsertPromptAsync(conn, tx, rq.Name, rq.Value, ct);
            await tx.CommitAsync(ct);

            return new AddPromptRs
            {
                Data = new PromptData
                {
                    PromptID = promptId,
                    Name = rq.Name,
                    Value = rq.Value,
                    ModifiedDate = DateTime.UtcNow
                }
            };
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task UpdatePromptAsync(UpdatePromptRq rq, CancellationToken ct = default)
    {
        rq.Value = (rq.Value ?? "").Trim();
        rq.Name = (rq.Name ?? "").Trim();
        new UpdatePromptRqValidator().ValidateAndThrow(rq);

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await _db.ExistsAsync(conn, tx, rq.PromptID, ct))
                throw new InvalidOperationException("El prompt especificado no existe.");

            await _db.UpdatePromptAsync(conn, tx, rq.PromptID, rq.Name, rq.Value, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task DeletePromptAsync(DeletePromptRq rq, CancellationToken ct = default)
    {
        new DeletePromptRqValidator().ValidateAndThrow(rq);

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await _db.DeleteByIdAsync(conn, tx, rq.PromptID, ct))
                throw new InvalidOperationException("El prompt especificado no existe.");

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }
}
