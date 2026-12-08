using System;
using BDTool.Contracts.Operations;

namespace BDTool.Operations.Input;

/// <summary>操作输入的格式错误。</summary>
public sealed class OperationInputException : Exception
{
    public OperationFieldRequirement? Requirement { get; }

    public OperationInputException(string message) : base(message) { }

    public OperationInputException(string message, OperationFieldRequirement? requirement)
        : base(message)
    {
        Requirement = requirement;
    }

    public OperationInputException(string message, Exception innerException) : base(message, innerException) { }

    public OperationInputException(string message, Exception innerException, OperationFieldRequirement? requirement)
        : base(message, innerException)
    {
        Requirement = requirement;
    }
}
