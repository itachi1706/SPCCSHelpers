namespace SPCCSHelpers.Tests.TestUtilities;

/// <summary>
/// Sets environment variables for the lifetime of the scope and restores the previous values on dispose.
///
/// Most helpers in this library read environment variables in field initialisers (i.e. at construction time),
/// so create the scope BEFORE constructing the object under test. Test classes that use this must be in the
/// "EnvironmentVariableDependent" collection, which disables parallelisation.
/// </summary>
public sealed class EnvironmentVariableScope : IDisposable
{
    private readonly Dictionary<string, string?> _originals = new();

    public EnvironmentVariableScope(params (string Key, string? Value)[] variables)
    {
        foreach (var (key, value) in variables)
        {
            Set(key, value);
        }
    }

    public EnvironmentVariableScope Set(string key, string? value)
    {
        if (!_originals.ContainsKey(key))
        {
            _originals[key] = Environment.GetEnvironmentVariable(key);
        }

        Environment.SetEnvironmentVariable(key, value);
        return this;
    }

    public void Dispose()
    {
        foreach (var (key, value) in _originals)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }
}
