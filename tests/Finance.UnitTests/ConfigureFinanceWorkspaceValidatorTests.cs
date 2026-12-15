using Finance.Application.Features.ConfigureWorkspace;
using Shouldly;
using Xunit;

namespace Finance.UnitTests;

[Trait("Category", "Unit")]
public sealed class ConfigureFinanceWorkspaceValidatorTests
{
    private readonly ConfigureFinanceWorkspaceValidator _validator = new();

    [Theory]
    [InlineData("€€€")]
    [InlineData("123")]
    [InlineData("E1R")]
    [InlineData("EU")]
    [InlineData("EURO")]
    [InlineData("   ")]
    public void ShouldRejectNonIso4217CurrencyWithSelfCorrectingGuidance(string invalidCurrency)
    {
        var command = new ConfigureFinanceWorkspaceCommand(
            Guid.NewGuid(),
            Guid.NewGuid(),
            invalidCurrency,
            "EQUAL");

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e =>
            e.PropertyName == nameof(ConfigureFinanceWorkspaceCommand.Currency) &&
            e.ErrorMessage.Contains("ISO-4217", StringComparison.OrdinalIgnoreCase) &&
            e.ErrorMessage.Contains("EUR", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("EUR")]
    [InlineData("usd")]
    [InlineData(" eur ")]
    [InlineData("GBP")]
    public void ShouldAcceptThreeLetterAsciiIso4217CurrencyIncludingWhitespacePadding(string validCurrency)
    {
        var command = new ConfigureFinanceWorkspaceCommand(
            Guid.NewGuid(),
            Guid.NewGuid(),
            validCurrency,
            "EQUAL");

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeTrue();
    }
}
