using System;
using System.Net.Http;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Wellcome.Dds.Repositories.Catalogue;
using Wellcome.Dds.Repositories.Identifiers;
using Xunit;
using Xunit.Abstractions;

namespace Wellcome.Dds.Repositories.Tests.Identifiers;

/// <summary>
/// Runs the cross-check against the real Identifiers API and catalogue API, as the workflow
/// runner does in shadow mode. Excluded from CI by the Category filter; set the IDENTIFIERS_API_KEY
/// environment variable to run locally.
/// </summary>
[Trait("Category", "Manual")]
public class IdentityCrossCheckLiveTests
{
    private readonly ITestOutputHelper output;
    private readonly WellcomeCollectionCatalogue catalogue;
    private readonly IdentityCrossCheck sut;
    private readonly bool hasKey;

    public IdentityCrossCheckLiveTests(ITestOutputHelper output)
    {
        this.output = output;
        var apiKey = Environment.GetEnvironmentVariable("IDENTIFIERS_API_KEY");
        hasKey = !string.IsNullOrWhiteSpace(apiKey);
        var identifiersApi = new WellcomeCollectionIdentifiersApi(
            Options.Create(new IdentifiersApiOptions { ApiKey = apiKey }),
            new HttpClient(), NullLogger<WellcomeCollectionIdentifiersApi>.Instance);
        catalogue = new WellcomeCollectionCatalogue(
            Options.Create(new DdsOptions
            {
                WellcomeCollectionApi = "https://api.wellcomecollection.org",
                ApiWorkTemplate = "https://api.wellcomecollection.org/catalogue/v2/works"
            }),
            new HttpClient(), NullLogger<WellcomeCollectionCatalogue>.Instance);
        sut = new IdentityCrossCheck(identifiersApi, catalogue, NullLogger<IdentityCrossCheck>.Instance);
    }

    [Theory]
    [InlineData("b30074976")]
    [InlineData("b16675630")]
    [InlineData("b30777537")]
    [InlineData("b2874391x")]
    [InlineData("ARTCOO/B/15")]
    [InlineData("PPHTH/B/2/89/8/11")]
    [InlineData("PPJLE/A/5/3")]
    public async Task Registry_And_Search_Agree_For_An_Existing_Item(string package)
    {
        if (!hasKey) return;

        // Arrange - as the workflow runner does
        var identity = ParsingIdentityService.Parse(package);
        var bySearch = await catalogue.GetWorkByOtherIdentifier(identity.PackageIdentifier);

        // Act
        var result = await sut.Check(identity, bySearch?.Id);
        output.WriteLine($"{package}: {result.Outcome}; search {result.SearchWorkId}; registry {result.RegistryWorkId} via {result.RegistryCanonicalId}; "
                         + $"source borne out {result.SourceBorneOut}; types {string.Join(", ", result.RegistryWorkIdentifierTypes)}; error {result.Error}");

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Agree);
        result.SourceBorneOut.Should().BeTrue();
    }
}
