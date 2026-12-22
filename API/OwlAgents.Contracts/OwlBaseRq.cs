using System.Runtime.Serialization;
using FluentValidation;

namespace OwlAgents.Contracts;

/// <summary>Base type for OwlAgents request contracts.</summary>
[DataContract]
public abstract class OwlBaseRq;

public abstract class OwlBaseRqValidator<TRequest> : AbstractValidator<TRequest>
    where TRequest : OwlBaseRq;
