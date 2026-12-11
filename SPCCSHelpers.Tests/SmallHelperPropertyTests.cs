using System.Runtime.Serialization;
using SPCCSHelpers.Exceptions;

namespace SPCCSHelpers.Tests;

public class Base64HelperPropertyTests
{
    private readonly Base64Helper _helper = new();

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("héllo wörld")]
    [InlineData("日本語テキスト")]
    [InlineData("emoji 🚀✨")]
    [InlineData("line1\nline2\r\n\ttab")]
    public void EncodeThenDecode_roundTripsUtf8(string input)
    {
        Assert.Equal(input, _helper.DecodeString(_helper.EncodeString(input)));
    }

    [Fact]
    public void EncodeString_usesStandardAlphabetWithPadding()
    {
        // "ÿÿ" is UTF-8 bytes C3 BF C3 BF: output uses '/' (standard, not URL-safe, alphabet) and '=' padding.
        Assert.Equal("w7/Dvw==", _helper.EncodeString("ÿÿ"));
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("abc")] // wrong length / missing padding
    [InlineData("-_8")] // URL-safe alphabet is not accepted
    public void DecodeString_throwsFormatExceptionOnInvalidInput(string input)
    {
        Assert.Throws<FormatException>(() => _helper.DecodeString(input));
    }
}

public class RngHelperPropertyTests
{
    private readonly RngHelper _helper = new();

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 4)]
    [InlineData(3, 4)]
    [InlineData(16, 24)]
    [InlineData(32, 44)]
    [InlineData(64, 88)]
    public void GeneratePassword_returnsBase64OfRequestedByteCount(int size, int expectedLength)
    {
        var password = _helper.GeneratePassword(size);

        Assert.Equal(expectedLength, password.Length);
        Assert.Equal(size, Convert.FromBase64String(password).Length);
    }

    [Fact]
    public void GeneratePassword_producesDistinctValues()
    {
        var values = Enumerable.Range(0, 200).Select(_ => _helper.GeneratePassword(16)).ToHashSet();

        Assert.Equal(200, values.Count);
    }

    [Fact]
    public void GeneratePassword_negativeSize_throws()
    {
        Assert.Throws<OverflowException>(() => _helper.GeneratePassword(-1));
    }
}

public class HttpResponseExceptionEdgeCaseTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Message_fallsBackToStatusOnlyWhenCustomMessageIsBlank(string custom)
    {
        var ex = new HttpResponseException(400, custom);

        Assert.Equal("HTTP Response Status Code 400.", ex.Message);
        Assert.Equal(custom, ex.CustomMessage);
    }

    [Fact]
    public void CanBeThrownAndCaughtAsException()
    {
        Action act = () => throw new HttpResponseException(403, "Forbidden");

        var caught = Assert.Throws<HttpResponseException>(act);

        Assert.Equal(403, caught.StatusCode);
        Assert.Equal("Forbidden : HTTP Response Status Code 403.", caught.Message);
        Assert.IsAssignableFrom<Exception>(caught);
    }

#pragma warning disable SYSLIB0050, SYSLIB0051 // exercising the legacy serialization constructor on purpose
    private sealed class DerivedHttpResponseException : HttpResponseException
    {
        public DerivedHttpResponseException(SerializationInfo info, StreamingContext context) : base(info, context)
        {
        }
    }

    [Fact]
    public void SerializationConstructor_isCallableFromDerivedTypes_butDoesNotRestoreStatusCode()
    {
        var info = new SerializationInfo(typeof(HttpResponseException), new FormatterConverter());
        new Exception("original").GetObjectData(info, new StreamingContext());

        var ex = new DerivedHttpResponseException(info, new StreamingContext());

        // StatusCode / CustomMessage are not part of the serialised state, so they come back as defaults.
        Assert.Equal(0, ex.StatusCode);
        Assert.Null(ex.CustomMessage);
        Assert.Equal("HTTP Response Status Code 0.", ex.Message);
    }
#pragma warning restore SYSLIB0050, SYSLIB0051
}
