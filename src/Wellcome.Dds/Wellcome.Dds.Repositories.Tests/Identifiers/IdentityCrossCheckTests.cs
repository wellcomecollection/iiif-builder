using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Wellcome.Dds.Repositories.Identifiers;
using Xunit;

namespace Wellcome.Dds.Repositories.Tests.Identifiers;

public class IdentityCrossCheckTests
{
    private const string MetsCanonicalId = "metswork";
    private const string PublicWorkId = "pubwork1";

    private readonly IIdentifiersApi identifiersApi = A.Fake<IIdentifiersApi>();
    private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
    private readonly IdentityCrossCheck sut;

    public IdentityCrossCheckTests()
    {
        A.CallTo(() => identifiersApi.IsEnabled).Returns(true);
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .Returns((IdentifierSet) null);
        sut = new IdentityCrossCheck(identifiersApi, catalogue, NullLogger<IdentityCrossCheck>.Instance);
    }

    private static DdsIdentity Digitised(string bNumber = "b30074976") => ParsingIdentityService.Parse(bNumber);

    private void RegistryHasMetsRow(string value)
    {
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(SourceSystems.Mets, value, A<string>._))
            .Returns(new IdentifierSet { CanonicalId = MetsCanonicalId });
    }

    private void CatalogueRedirectsMetsWorkTo(string workId, params string[] identifierTypes)
    {
        var work = new Work
        {
            Id = workId,
            Identifiers = System.Array.ConvertAll(identifierTypes, type => new Identifier
            {
                IdentifierType = new LabelledEntity { Id = type, Label = type },
                Value = "any"
            })
        };
        A.CallTo(() => catalogue.GetWorkByWorkId(MetsCanonicalId)).Returns(work);
    }

    [Fact]
    public async Task Agrees_When_Both_Routes_Reach_The_Same_Work()
    {
        // Arrange
        RegistryHasMetsRow("b30074976");
        CatalogueRedirectsMetsWorkTo(PublicWorkId, "sierra-system-number", "mets");

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Agree);
        result.RegistryCanonicalId.Should().Be(MetsCanonicalId);
        result.RegistryWorkId.Should().Be(PublicWorkId);
        result.SourceBorneOut.Should().BeTrue();
    }

    [Fact]
    public async Task Disagrees_When_The_Routes_Reach_Different_Works()
    {
        // Arrange
        RegistryHasMetsRow("b30074976");
        CatalogueRedirectsMetsWorkTo("another1", "sierra-system-number");

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Disagree);
        result.SearchWorkId.Should().Be(PublicWorkId);
        result.RegistryWorkId.Should().Be("another1");
    }

    [Fact]
    public async Task Registry_Only_When_The_Search_Gave_No_Work()
    {
        // Arrange
        RegistryHasMetsRow("b30074976");
        CatalogueRedirectsMetsWorkTo(PublicWorkId, "sierra-system-number");

        // Act
        var result = await sut.Check(Digitised(), null);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.RegistryOnly);
    }

    [Fact]
    public async Task Search_Only_When_The_Registry_Has_No_Row()
    {
        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow);
        result.SourceBorneOut.Should().BeNull();
        A.CallTo(() => catalogue.GetWorkByWorkId(A<string>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task Search_Only_When_The_Catalogue_Has_No_Work_At_The_Canonical_Id(HttpStatusCode statusCode)
    {
        // Arrange
        RegistryHasMetsRow("b30074976");
        A.CallTo(() => catalogue.GetWorkByWorkId(MetsCanonicalId))
            .ThrowsAsync(new HttpRequestException("no work", null, statusCode));

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.SearchOnlyNoWorkAtCanonicalId);
        result.RegistryCanonicalId.Should().Be(MetsCanonicalId);
    }

    [Fact]
    public async Task Neither_When_No_Route_Finds_A_Work()
    {
        // Act
        var result = await sut.Check(Digitised(), null);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Neither);
    }

    [Fact]
    public async Task A_Failing_Registry_Is_Reported_And_Does_Not_Throw()
    {
        // Arrange
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .ThrowsAsync(new IdentifiersApiException("https://example.org/", HttpStatusCode.Forbidden, null));

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
        result.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_Failing_Catalogue_Is_Reported_And_Does_Not_Throw()
    {
        // Arrange
        RegistryHasMetsRow("b30074976");
        A.CallTo(() => catalogue.GetWorkByWorkId(MetsCanonicalId))
            .ThrowsAsync(new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway));

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
    }

    [Fact]
    public async Task A_Registry_That_Does_Not_Answer_Is_Given_Up_On()
    {
        // Arrange
        sut.Timeout = System.TimeSpan.FromMilliseconds(50);
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .Returns(new TaskCompletionSource<IdentifierSet>().Task); // never completes

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
        result.Error.Should().Contain("No answer within");
    }

    [Fact]
    public async Task A_Catalogue_That_Does_Not_Answer_Is_Given_Up_On()
    {
        // Arrange
        sut.Timeout = System.TimeSpan.FromMilliseconds(50);
        RegistryHasMetsRow("b30074976");
        A.CallTo(() => catalogue.GetWorkByWorkId(MetsCanonicalId))
            .Returns(new TaskCompletionSource<Work>().Task);

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
    }

    [Fact]
    public async Task Skipped_Without_Asking_When_The_Identifiers_Api_Is_Not_Enabled()
    {
        // Arrange
        A.CallTo(() => identifiersApi.IsEnabled).Returns(false);

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Skipped);
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Asks_The_Registry_For_An_Archive_Reference_As_The_Package_Identifier()
    {
        // Arrange
        RegistryHasMetsRow("PPCRI/A/1");
        CatalogueRedirectsMetsWorkTo(PublicWorkId, "calm-record-id", "calm-ref-no");

        // Act - as it arrives in a workflow message
        var result = await sut.Check(ParsingIdentityService.Parse("PPCRI_A_1"), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Agree);
        result.SourceBorneOut.Should().BeTrue();
    }

    [Theory]
    // today
    [InlineData("b30074976", "sierra-system-number", true)]
    [InlineData("PPCRI/A/1", "calm-record-id", true)]
    // after the migration, for an item that keeps its identifier
    [InlineData("b30074976", "folio-instance", true)]
    [InlineData("b30074976", "folio-instance-hrid", true)]
    [InlineData("PPCRI/A/1", "axiell-guid", true)]
    // a work from the other kind of system
    [InlineData("b30074976", "calm-record-id", false)]
    [InlineData("PPCRI/A/1", "sierra-system-number", false)]
    public async Task Stored_Source_Is_Judged_By_The_Identifier_Types_On_The_Work(
        string package, string identifierTypeOnWork, bool expectedBorneOut)
    {
        // Arrange
        RegistryHasMetsRow(package);
        CatalogueRedirectsMetsWorkTo(PublicWorkId, identifierTypeOnWork, "mets");

        // Act
        var result = await sut.Check(ParsingIdentityService.Parse(package), PublicWorkId);

        // Assert
        result.SourceBorneOut.Should().Be(expectedBorneOut);
        result.RegistryWorkIdentifierTypes.Should().Contain(identifierTypeOnWork);
    }
}
