using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Prompt;

// Columnas de owl.Prompt. Un prompt es nombre + texto: sin tipo ni proveedor (mig. 113).
[DataContract]
public sealed class PromptData
{
    [DataMember(Order = 1)] public int PromptID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public string Value { get; set; } = "";
    [DataMember(Order = 4)] public DateTime ModifiedDate { get; set; }
}
