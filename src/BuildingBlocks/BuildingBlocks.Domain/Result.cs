namespace BuildingBlocks.Domain;

public interface IResult
{
    bool IsSuccess { get; }
    bool IsFailure { get; }
    DomainError DomainError { get; }
}

public class Result : IResult
{
    protected Result(bool isSuccess, DomainError error)
    {
        if (isSuccess && error != DomainError.None)
        {
            throw new InvalidOperationException("Un resultado exitoso no puede contener un error.");
        }

        if (!isSuccess && error == DomainError.None)
        {
            throw new InvalidOperationException("Un resultado fallido debe especificar un DomainError.");
        }

        IsSuccess = isSuccess;
        Error = error;
    }

    public bool IsSuccess { get; }
    public bool IsFailure => !IsSuccess;
    public DomainError Error { get; }
    DomainError IResult.DomainError => Error;

    public static Result Success() => new(true, DomainError.None);

    public static Result Failure(DomainError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new Result(false, error);
    }

    public static Result<TValue> Success<TValue>(TValue value) => new(value, true, DomainError.None);

    public static Result<TValue> Failure<TValue>(DomainError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new Result<TValue>(default, false, error);
    }
}

public sealed class Result<TValue> : Result
{
    private readonly TValue? _value;

    internal Result(TValue? value, bool isSuccess, DomainError error)
        : base(isSuccess, error)
    {
        _value = value;
    }

    public TValue Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException($"No se puede acceder a Value cuando el resultado falló: [{Error.Code}] {Error.Message}");

    public static implicit operator Result<TValue>(TValue value) => Success(value);

    public static implicit operator Result<TValue>(DomainError error) => Failure<TValue>(error);
}
