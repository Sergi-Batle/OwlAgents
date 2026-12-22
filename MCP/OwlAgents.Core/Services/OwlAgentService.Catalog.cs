using System.Globalization;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Services;

public sealed partial class OwlAgentService
{
    public async Task<AgentProvidersResult> GetProvidersAsync(CancellationToken cancellationToken)
    {
        var capabilities = await api.GetAsync<GetAgentProviderCapabilitiesRs>(
            $"{Agents}/providers/capabilities", cancellationToken);
        var catalog = await GetProviderCatalogAsync(cancellationToken);

        var providers = (capabilities.Providers ?? [])
            .Select(provider =>
            {
                var row = catalog.FirstOrDefault(entry =>
                    string.Equals(entry.ProviderKey, provider.ProviderKey, StringComparison.OrdinalIgnoreCase));
                return new AgentProviderInfo(
                    provider.ProviderKey,
                    row?.Name ?? provider.ProviderKey,
                    row?.AgentProviderTypeID,
                    provider.Aliases ?? [],
                    provider.SupportsResume,
                    provider.SupportsSteering,
                    provider.SupportsFileChanges,
                    provider.SupportsUsageReporting,
                    provider.SupportsImages,
                    provider.SupportsFollowUp,
                    provider.SupportsManualCompaction,
                    provider.SupportsSessionListing,
                    provider.ThinkingLevels ?? [],
                    provider.ThinkingNote);
            })
            .OrderBy(provider => provider.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AgentProvidersResult(providers, providers.Count);
    }

    public async Task<AgentMachinesResult> GetMachinesAsync(CancellationToken cancellationToken)
    {
        var machines = await ListMachinesAsync(cancellationToken);
        return new AgentMachinesResult(
            machines,
            machines.Count,
            new HostInfo(host.MachineName, host.UserName, host.UserDomain, host.UserProfile, host.Os),
            LocalMachine(machines)?.MachineId);
    }

    public async Task<AgentWorkspacesResult> GetWorkspacesAsync(CancellationToken cancellationToken)
    {
        var response = await api.GetAsync<GetAgentWorkspacesRs>($"{Agents}/workspaces", cancellationToken);
        var workspaces = (response.Workspaces ?? []).ToList();
        return new AgentWorkspacesResult(workspaces, workspaces.Count);
    }

    public async Task<AgentModelsResult> GetModelsAsync(string provider, CancellationToken cancellationToken)
    {
        var catalog = await GetProviderCatalogAsync(cancellationToken);
        var resolved = ResolveProvider(catalog, provider);
        var models = await GetModelsAsync(resolved, cancellationToken);
        return new AgentModelsResult(resolved.ProviderKey, models, models.Count);
    }

    /// <summary>
    /// El catalogo de configuraciones de <c>owl.Agent</c>, cada una resuelta contra
    /// <c>owl.LlmType</c> para que el proveedor y el modelo salgan listos para arrancar la sesion.
    /// Los prompts asignados son una llamada por agente, por eso se pueden dejar fuera.
    /// </summary>
    public async Task<AgentListResult> GetAgentListAsync(
        bool includePrompts, CancellationToken cancellationToken)
    {
        var agents = await GetAgentCatalogAsync(includePrompts, cancellationToken);
        return new AgentListResult(agents, agents.Count, includePrompts);
    }

    /// <summary>
    /// Las configuraciones tal como las devuelve la API, que ya vienen resueltas contra el catalogo
    /// de modelos: una sola llamada, sin cruzar nada en memoria. Lo usan el listado y el arranque.
    /// </summary>
    private async Task<IReadOnlyList<AgentConfigInfo>> GetAgentCatalogAsync(
        bool includePrompts, CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetAgentConfigsRq, GetAgentConfigsRs>(
            $"{AgentConfigs}/search", new GetAgentConfigsRq(), cancellationToken);

        var configs = (response.Agents ?? [])
            .OrderBy(config => config.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var agents = new List<AgentConfigInfo>(configs.Count);
        foreach (var config in configs)
        {
            var prompts = includePrompts
                ? await GetAgentPromptsAsync(config.AgentConfigID, cancellationToken)
                : [];

            agents.Add(new AgentConfigInfo(
                config.AgentConfigID,
                config.Name,
                config.LlmTypeID,
                config.LlmTypeName,
                config.ProviderKey,
                ThinkingLevels(config.ThinkingOptions),
                prompts,
                config.ModelId,
                config.DefaultThinking));
        }

        return agents;
    }

    /// <summary>
    /// Los presets de arranque de <c>owl.AgentSessionConfig</c>: "con que agente y con que prompt".
    /// <paramref name="devOnly"/> deja solo los marcados como de desarrollo, que son los que la
    /// parte the issue tracker usa para sus sesiones.
    /// </summary>
    public async Task<AgentSessionConfigListResult> GetSessionConfigsAsync(
        bool devOnly, CancellationToken cancellationToken)
    {
        var catalog = await GetSessionConfigCatalogAsync(cancellationToken);
        var rows = devOnly
            ? catalog.Where(config => config.IsDevSession).ToList()
            : catalog;

        return new AgentSessionConfigListResult(rows, rows.Count, devOnly);
    }

    /// <summary>
    /// La biblioteca de prompts de <c>owl.Prompt</c>. Con <paramref name="promptId"/> devuelve solo
    /// esa fila. <paramref name="includeValue"/> anade el texto entero: el listado corto se queda en
    /// nombre, primera linea y tamano porque la biblioteca completa con cuerpos no cabe en el limite
    /// de tokens de un cliente MCP.
    /// </summary>
    public async Task<AgentPromptListResult> GetPromptsAsync(
        int? promptId, bool includeValue, CancellationToken cancellationToken)
    {
        var catalog = await GetPromptCatalogAsync(cancellationToken);
        if (promptId is int id)
        {
            var found = catalog.FirstOrDefault(prompt => prompt.PromptID == id)
                ?? throw new ArgumentException($"Prompt {id} does not exist in owl.Prompt.");
            // Pedir uno por id es pedir su texto: no hay listado que recortar.
            return new AgentPromptListResult([found], 1, IncludeValue: true);
        }

        var rows = includeValue ? catalog : [.. catalog.Select(prompt => prompt with { Value = null })];
        return new AgentPromptListResult(rows, rows.Count, includeValue);
    }

    /// <summary>Alta en <c>owl.Prompt</c>: nombre + texto de la plantilla.</summary>
    public async Task<AgentPromptSaveResult> CreatePromptAsync(
        string name, string value, CancellationToken cancellationToken)
    {
        var request = new AddPromptRq { Name = Required(name, "name"), Value = Required(value, "value") };
        var response = await api.PostAsync<AddPromptRq, AddPromptRs>(
            $"{Agents}/prompts", request, cancellationToken);

        var data = response.Data
            ?? throw new InvalidOperationException("OwlAgents.Api did not return the created prompt.");
        return new AgentPromptSaveResult(Describe(data), Created: true);
    }

    /// <summary>
    /// Edicion de <c>owl.Prompt</c>. El contrato de la API reemplaza nombre y texto a la vez, asi que
    /// lo que no se pasa se rellena con lo que la fila ya tiene: se puede renombrar sin reenviar el
    /// cuerpo y reescribir el cuerpo sin repetir el nombre.
    /// </summary>
    public async Task<AgentPromptSaveResult> UpdatePromptAsync(
        int promptId, string? name, string? value, CancellationToken cancellationToken)
    {
        if (promptId <= 0)
        {
            throw new ArgumentException("promptId has to be the id of a row in owl.Prompt.");
        }

        if (name is null && value is null)
        {
            throw new ArgumentException("An update needs name, value or both.");
        }

        var catalog = await GetPromptCatalogAsync(cancellationToken);
        var current = catalog.FirstOrDefault(prompt => prompt.PromptID == promptId)
            ?? throw new ArgumentException($"Prompt {promptId} does not exist in owl.Prompt.");

        var request = new UpdatePromptRq
        {
            PromptID = promptId,
            Name = name is null ? current.Name : Required(name, "name"),
            Value = value is null ? current.Value ?? "" : Required(value, "value")
        };

        await api.PutAsync($"{Agents}/prompts", request, cancellationToken);
        return new AgentPromptSaveResult(
            Describe(new PromptData(promptId, request.Name, request.Value, DateTime.UtcNow)),
            Created: false);
    }

    private static string Required(string value, string what) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"The {what} cannot be empty.")
            : value.Trim();

    private static AgentPromptInfo Describe(PromptData prompt)
    {
        var text = prompt.Value ?? "";
        var firstLine = text.ReplaceLineEndings("\n").Split('\n')
            .FirstOrDefault(line => line.Trim().Length > 0)?.Trim() ?? "";
        return new AgentPromptInfo(
            prompt.PromptID,
            prompt.Name,
            firstLine.Length <= 120 ? firstLine : firstLine[..120],
            text.Length,
            prompt.ModifiedDate,
            text);
    }

    /// <summary>
    /// El catalogo entero de prompts con su texto, ordenado por nombre. <c>prompts/search</c> no
    /// filtra por id ni por nombre, asi que leerlo entero es la unica lectura que hay.
    /// </summary>
    private async Task<IReadOnlyList<AgentPromptInfo>> GetPromptCatalogAsync(
        CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetPromptsRq, GetPromptsRs>(
            $"{Agents}/prompts/search", new GetPromptsRq(), cancellationToken);

        return [.. (response.Prompts ?? [])
            .OrderBy(prompt => prompt.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(prompt => prompt.PromptID)
            .Select(Describe)];
    }

    /// <summary>
    /// El catalogo entero de presets, ordenado por nombre. Lo usan el listado y el arranque, que
    /// tiene que resolver el preset que le pasan por nombre o por id.
    /// </summary>
    private async Task<IReadOnlyList<AgentSessionConfigInfo>> GetSessionConfigCatalogAsync(
        CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetAgentSessionConfigsRq, GetAgentSessionConfigsRs>(
            $"{Agents}/session-configs/search", new GetAgentSessionConfigsRq(), cancellationToken);

        return [.. (response.SessionConfigs ?? [])
            .OrderBy(config => config.Name, StringComparer.OrdinalIgnoreCase)
            .Select(config => new AgentSessionConfigInfo(
                config.AgentSessionConfigID,
                config.Name,
                config.AgentID,
                config.AgentName,
                config.PromptID,
                config.PromptName,
                config.TicketStatusName,
                config.IsDevSession))];
    }

    /// <summary>
    /// Page SQL Server sessions on the server. The unpaged legacy path is retained only for
    /// internal idempotency checks, which must examine every historical session.
    /// </summary>
}
