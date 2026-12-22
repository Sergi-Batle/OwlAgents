using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agent;

/// <summary>
/// Configuracion persistida en owl.Agent, resuelta contra owl.LlmType y owl.AgentProviderType.
/// El arranque de sesion sale siempre de una de estas filas, asi que la fila tiene que traer todo
/// lo que decide el arranque: proveedor, modelo ejecutable y niveles de thinking del modelo.
/// Una configuracion cuyo LlmTypeID ya no este en el catalogo se lista con ProviderKey vacio en
/// vez de desaparecer: se puede nombrar, y falla diciendo que su modelo no existe.
/// </summary>
[DataContract]
public sealed class AgentConfigData
{
    [DataMember(Order = 1)] public int AgentConfigID { get; set; }
    [DataMember(Order = 2)] public int LlmTypeID { get; set; }
    [DataMember(Order = 3)] public string LlmTypeName { get; set; } = "";
    [DataMember(Order = 4)] public string Name { get; set; } = "";
    [DataMember(Order = 5)] public string? Description { get; set; }

    /// <summary>Nivel de thinking con el que arranca el agente. NULL = sin configurar.</summary>
    [DataMember(Order = 6)] public string? DefaultThinking { get; set; }

    /// <summary>ProviderKey del proveedor del modelo. Vacio si el modelo falta del catalogo.</summary>
    [DataMember(Order = 7)] public string ProviderKey { get; set; } = "";

    /// <summary>Id ejecutable del modelo en el CLI del proveedor.</summary>
    [DataMember(Order = 8)] public string? ModelId { get; set; }

    /// <summary>Niveles de thinking del modelo, separados por coma, tal como los guarda owl.LlmType.</summary>
    [DataMember(Order = 9)] public string? ThinkingOptions { get; set; }
}
