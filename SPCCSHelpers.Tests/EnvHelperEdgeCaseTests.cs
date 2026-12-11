using SPCCSHelpers.Tests.TestUtilities;

namespace SPCCSHelpers.Tests;

[Collection("EnvironmentVariableDependent")]
public class EnvHelperEdgeCaseTests
{
    private const string Key = "SPCCSHELPERS_ENV_EDGE_CASE";

    [Theory]
    [InlineData(null, true, false)] // unset defaults to Development
    [InlineData("", true, false)] // empty is treated as unset
    [InlineData("Development", true, false)]
    [InlineData("DEVELOPMENT", true, false)] // case-insensitive
    [InlineData("production", false, true)]
    [InlineData("Production", false, true)]
    [InlineData("Staging", false, false)]
    public void EnvironmentDetection(string? value, bool isDevelopment, bool isProduction)
    {
        using var _ = new EnvironmentVariableScope(("ASPNETCORE_ENVIRONMENT", value));

        Assert.Equal(isDevelopment, EnvHelper.IsDevelopmentEnvironment());
        Assert.Equal(isProduction, EnvHelper.IsProductionEnvironment());
    }

    [Fact]
    public void GetString_withDefault_treatsEmptyAsUnset_butKeepsWhitespace()
    {
        using var scope = new EnvironmentVariableScope((Key, ""));
        Assert.Equal("fallback", EnvHelper.GetString(Key, "fallback"));

        scope.Set(Key, " ");
        Assert.Equal(" ", EnvHelper.GetString(Key, "fallback"));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("99999999999")] // overflows int
    public void GetInt_withDefault_returnsDefaultWhenValueCannotBeParsed(string value)
    {
        using var _ = new EnvironmentVariableScope((Key, value));

        Assert.Equal(7, EnvHelper.GetInt(Key, 7));
    }

    [Fact]
    public void GetInt_withoutDefault_throwsFormatExceptionForInvalidValue()
    {
        using var _ = new EnvironmentVariableScope((Key, "abc"));

        Assert.Throws<FormatException>(() => EnvHelper.GetInt(Key));
    }

    [Fact]
    public void GetLong_parsesValuesBeyondIntRange_andFallsBackOnInvalid()
    {
        using var scope = new EnvironmentVariableScope((Key, "99999999999"));
        Assert.Equal(99999999999L, EnvHelper.GetLong(Key));

        scope.Set(Key, "not-a-number");
        Assert.Equal(-1L, EnvHelper.GetLong(Key, -1L));
    }

    [Fact]
    public void GetDouble_fallsBackOnInvalid()
    {
        using var _ = new EnvironmentVariableScope((Key, "not-a-number"));

        Assert.Equal(2.5, EnvHelper.GetDouble(Key, 2.5));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("FALSE", false)]
    [InlineData(" true ", true)] // bool.Parse trims whitespace
    public void GetBool_parsesCaseInsensitiveTrueFalse(string value, bool expected)
    {
        using var _ = new EnvironmentVariableScope((Key, value));

        Assert.Equal(expected, EnvHelper.GetBool(Key));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("on")]
    [InlineData("")]
    public void GetBool_withDefault_onlyAcceptsTrueOrFalse_otherwiseReturnsDefault(string value)
    {
        // Common truthy spellings such as "1"/"yes"/"on" are NOT accepted: the default wins.
        using var _ = new EnvironmentVariableScope((Key, value));

        Assert.False(EnvHelper.GetBool(Key, false));
        Assert.True(EnvHelper.GetBool(Key, true));
    }

    [Fact]
    public void GetStringArr_trimsEntries_andKeepsEmptySegments()
    {
        using var _ = new EnvironmentVariableScope((Key, " a , b,,c "));

        Assert.Equal(["a", "b", "", "c"], EnvHelper.GetStringArr(Key)!);
        Assert.Equal(["a", "b", "", "c"], EnvHelper.GetStringList(Key));
    }

    [Fact]
    public void GetStringArr_returnsNullForEmptyValue()
    {
        using var _ = new EnvironmentVariableScope((Key, ""));

        Assert.Null(EnvHelper.GetStringArr(Key));
        Assert.Null(EnvHelper.GetStringList(Key));
    }
}
