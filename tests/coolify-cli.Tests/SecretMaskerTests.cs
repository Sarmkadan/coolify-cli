using Xunit;
using FluentAssertions;
using CoolifyCli.Services;

namespace CoolifyCli.Tests;

/// <summary>
/// Tests for the SecretMasker class.
/// </summary>
public class SecretMaskerTests
{
    private readonly SecretMasker _masker = new();

    /// <summary>
    /// Tests that a 9-character secret reveals none of its characters.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldFullyMask_WhenValueIsShorterThan16Characters()
    {
        var result = _masker.MaskSecret("hunter222", isSecret: true);

        result.Should().Be("********");
    }

    /// <summary>
    /// Tests that the mask length does not depend on the length of the secret.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldUseSameMaskLength_RegardlessOfValueLength()
    {
        var shortResult = _masker.MaskSecret("abc", isSecret: true);
        var longerResult = _masker.MaskSecret("abcdefghijklmn", isSecret: true);

        shortResult.Should().Be(longerResult);
    }

    /// <summary>
    /// Tests that values of 16+ characters keep only the last 4 characters.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldKeepOnlyLastFourCharacters_WhenValueIsAtLeast16Characters()
    {
        var result = _masker.MaskSecret("abcdEFGHijklMNOPqrst", isSecret: true);

        result.Should().Be("********qrst");
        result.Should().NotContain("abcd");
    }

    /// <summary>
    /// Tests that a 16-character value is the boundary for showing a suffix.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldShowSuffix_AtExactlySixteenCharacters()
    {
        var result = _masker.MaskSecret("0123456789abcdef", isSecret: true);

        result.Should().Be("********cdef");
    }

    /// <summary>
    /// Tests that a 15-character value is fully masked.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldFullyMask_AtFifteenCharacters()
    {
        var result = _masker.MaskSecret("0123456789abcde", isSecret: true);

        result.Should().Be("********");
    }

    /// <summary>
    /// Tests that a value is not matched against key-name patterns when no key is supplied.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldNotMaskValue_WhenValueLooksLikeSecretKeyAndNoKeyGiven()
    {
        var result = _masker.MaskSecret("monkey-patch", isSecret: false);

        result.Should().Be("monkey-patch");
    }

    /// <summary>
    /// Tests that a key-name pattern on the key masks the value.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldMaskValue_WhenKeyMatchesSecretPattern()
    {
        var result = _masker.MaskSecret("abcdEFGHijklMNOPqrst", isSecret: false, key: "GITHUB_TOKEN");

        result.Should().Be("********qrst");
    }

    /// <summary>
    /// Tests that a non-secret key leaves its value untouched.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldNotMaskValue_WhenKeyIsNotSecretLike()
    {
        var result = _masker.MaskSecret("plain-value-here-1234", isSecret: false, key: "APP_NAME");

        result.Should().Be("plain-value-here-1234");
    }

    /// <summary>
    /// Tests that an empty value is returned unchanged.
    /// </summary>
    [Fact]
    public void MaskSecret_ShouldReturnEmpty_WhenValueIsEmpty()
    {
        _masker.MaskSecret(string.Empty, isSecret: true).Should().BeEmpty();
    }

    /// <summary>
    /// Tests that MONKEY_NAME is not treated as a secret key.
    /// </summary>
    [Theory]
    [InlineData("MONKEY_NAME")]
    [InlineData("KEYBOARD_LAYOUT")]
    [InlineData("TOKENIZER_MODE")]
    [InlineData("PASSWORDLESS_LOGIN_ENABLED")]
    public void IsLikelySecretKey_ShouldReturnFalse_ForKeysThatOnlyContainPatternAsSubstring(string key)
    {
        _masker.IsLikelySecretKey(key).Should().BeFalse();
    }

    /// <summary>
    /// Tests that keys with a secret word as a whole segment are detected.
    /// </summary>
    [Theory]
    [InlineData("KEY")]
    [InlineData("API_KEY")]
    [InlineData("api-key")]
    [InlineData("my.db.password")]
    [InlineData("SECRET_KEY_BASE")]
    [InlineData("DATABASE_URL")]
    [InlineData("CLIENT_SECRET")]
    [InlineData("APIKEY")]
    public void IsLikelySecretKey_ShouldReturnTrue_ForKeysWithSecretSegment(string key)
    {
        _masker.IsLikelySecretKey(key).Should().BeTrue();
    }

    /// <summary>
    /// Tests that empty or whitespace keys are not secret.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void IsLikelySecretKey_ShouldReturnFalse_ForBlankKey(string key)
    {
        _masker.IsLikelySecretKey(key).Should().BeFalse();
    }

    /// <summary>
    /// Tests that the first key=value occurrence in a message is masked.
    /// </summary>
    [Fact]
    public void MaskExceptionMessage_ShouldMaskFirstSecretValue()
    {
        var result = _masker.MaskExceptionMessage("Failed: API_KEY=abcdEFGHijklMNOPqrst");

        result.Should().Be("Failed: API_KEY=********qrst");
    }

    /// <summary>
    /// Tests that every secret key=value occurrence in a message is masked, not just the first.
    /// </summary>
    [Fact]
    public void MaskExceptionMessage_ShouldMaskEverySecretOccurrence()
    {
        var message = "Import failed: DB_PASSWORD=firstsecretvalue1234, API_TOKEN=secondsecretvalue5678; retry";

        var result = _masker.MaskExceptionMessage(message);

        result.Should().Be("Import failed: DB_PASSWORD=********1234, API_TOKEN=********5678; retry");
        result.Should().NotContain("firstsecret");
        result.Should().NotContain("secondsecret");
    }

    /// <summary>
    /// Tests that non-secret key=value pairs in a message are left alone.
    /// </summary>
    [Fact]
    public void MaskExceptionMessage_ShouldKeepNonSecretPairs()
    {
        var result = _masker.MaskExceptionMessage("Invalid: MONKEY_NAME=monkey-patch, APP_NAME=demo");

        result.Should().Be("Invalid: MONKEY_NAME=monkey-patch, APP_NAME=demo");
    }

    /// <summary>
    /// Tests that the supplied key is masked when it appears as key=value.
    /// </summary>
    [Fact]
    public void MaskExceptionMessage_ShouldMaskSuppliedKey_WhenPresentAsKeyValue()
    {
        var result = _masker.MaskExceptionMessage("Rejected MY_VALUE=abcdEFGHijklMNOPqrst", "my_value");

        result.Should().Be("Rejected MY_VALUE=********qrst");
    }

    /// <summary>
    /// Tests that a message without key=value pairs is returned unchanged.
    /// </summary>
    [Fact]
    public void MaskExceptionMessage_ShouldReturnMessageUnchanged_WhenNoKeyValuePairs()
    {
        const string message = "Application not found";

        _masker.MaskExceptionMessage(message).Should().Be(message);
    }
}
