using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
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
            .Returns(LateAnswer<IdentifierSet>());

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
            .Returns(LateAnswer<Work>());

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
    }

    /// <summary>
    /// An answer that comes long after the timeout, but does come: if the timeout were lost the test
    /// would fail on its assertion and not hang the run.
    /// </summary>
    private static async Task<T> LateAnswer<T>() where T : class
    {
        await Task.Delay(System.TimeSpan.FromSeconds(5));
        return null;
    }

    [Fact]
    public async Task Skipped_And_Not_An_Error_When_Cancelled_Part_Way()
    {
        // Arrange - the service is stopping
        using var stopping = new CancellationTokenSource();
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .ReturnsLazily(() =>
            {
                stopping.Cancel();
                return LateAnswer<IdentifierSet>();
            });

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId, stopping.Token);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Skipped);
        result.SkipReason.Should().Be(IdentityCrossCheck.CancelledMessage);
        result.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_Cancellation_That_Is_Not_The_Service_Stopping_Is_An_Error()
    {
        // Arrange - a request that was cancelled for some reason of its own
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .ThrowsAsync(new TaskCanceledException("the request was cancelled"));

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
        result.SkipReason.Should().BeNull();
    }

    [Fact]
    public async Task A_Long_Error_From_The_Registry_Is_Cut_Short_And_Kept_To_One_Line()
    {
        // Arrange - as when a gateway answers with a page of HTML
        var page = "<html>\r\n" + new string('x', 5000) + "</html>";
        A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
            .ThrowsAsync(new System.InvalidOperationException(page));

        // Act
        var result = await sut.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Error);
        result.Error.Length.Should().BeLessThan(IdentityCrossCheck.MaxErrorLength + 10);
        result.Error.Should().NotContain("\n").And.NotContain("\r");
    }

    [Fact]
    public async Task Agreement_Is_A_Warning_When_The_Stored_Source_Is_Not_Borne_Out()
    {
        // Arrange - a b number whose work has nothing from a library system
        var logger = A.Fake<ILogger<IdentityCrossCheck>>();
        A.CallTo(() => logger.IsEnabled(A<LogLevel>._)).Returns(true);
        RegistryHasMetsRow("b30074976");
        CatalogueRedirectsMetsWorkTo(PublicWorkId, "calm-record-id");

        // Act
        var result = await new IdentityCrossCheck(identifiersApi, catalogue, logger).Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Agree);
        result.SourceBorneOut.Should().BeFalse();
        A.CallTo(logger).Where(call => call.Method.Name == "Log" && call.GetArgument<LogLevel>(0) == LogLevel.Warning)
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Skipped_Check_Is_Logged_For_Debugging_Only()
    {
        // Arrange
        var logger = A.Fake<ILogger<IdentityCrossCheck>>();
        A.CallTo(() => logger.IsEnabled(A<LogLevel>._)).Returns(true);
        A.CallTo(() => identifiersApi.IsEnabled).Returns(false);

        // Act
        var result = await new IdentityCrossCheck(identifiersApi, catalogue, logger).Check(Digitised(), PublicWorkId);

        // Assert
        result.SkipReason.Should().Be(IdentityCrossCheck.NotEnabledMessage);
        A.CallTo(logger).Where(call => call.Method.Name == "Log" && call.GetArgument<LogLevel>(0) == LogLevel.Debug)
            .MustHaveHappenedOnceExactly();
        A.CallTo(logger).Where(call => call.Method.Name == "Log").MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Does_Not_Throw_When_Logging_Fails()
    {
        // Arrange
        var logger = A.Fake<ILogger<IdentityCrossCheck>>();
        A.CallTo(logger).Throws(new System.InvalidOperationException("the logger is broken"));
        A.CallTo(() => logger.IsEnabled(A<LogLevel>._)).Returns(true);
        var withBrokenLogger = new IdentityCrossCheck(identifiersApi, catalogue, logger);
        RegistryHasMetsRow("b30074976");
        CatalogueRedirectsMetsWorkTo(PublicWorkId, "sierra-system-number");

        // Act
        var result = await withBrokenLogger.Check(Digitised(), PublicWorkId);

        // Assert
        result.Outcome.Should().Be(IdentityCrossCheckOutcome.Agree);
    }

    [Theory]
    [InlineData(IdentityCrossCheckOutcome.Agree, LogLevel.Information)]
    [InlineData(IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow, LogLevel.Information)] // expected for a new bag
    [InlineData(IdentityCrossCheckOutcome.Disagree, LogLevel.Warning)]
    [InlineData(IdentityCrossCheckOutcome.RegistryOnly, LogLevel.Warning)]
    [InlineData(IdentityCrossCheckOutcome.Neither, LogLevel.Warning)]
    public async Task Only_What_Is_Worth_A_Look_Is_Logged_As_A_Warning(IdentityCrossCheckOutcome outcome, LogLevel expected)
    {
        // Arrange
        var logger = A.Fake<ILogger<IdentityCrossCheck>>();
        A.CallTo(() => logger.IsEnabled(A<LogLevel>._)).Returns(true);
        var withLogger = new IdentityCrossCheck(identifiersApi, catalogue, logger);
        string searchWorkId = PublicWorkId;
        switch (outcome)
        {
            case IdentityCrossCheckOutcome.Agree:
                RegistryHasMetsRow("b30074976");
                CatalogueRedirectsMetsWorkTo(PublicWorkId, "sierra-system-number");
                break;
            case IdentityCrossCheckOutcome.Disagree:
                RegistryHasMetsRow("b30074976");
                CatalogueRedirectsMetsWorkTo("another1", "sierra-system-number");
                break;
            case IdentityCrossCheckOutcome.RegistryOnly:
                RegistryHasMetsRow("b30074976");
                CatalogueRedirectsMetsWorkTo(PublicWorkId, "sierra-system-number");
                searchWorkId = null;
                break;
            case IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow:
                A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
                    .Returns((IdentifierSet)null);
                break;
            case IdentityCrossCheckOutcome.Neither:
                A.CallTo(() => identifiersApi.GetSiblingsBySourceIdentifier(A<string>._, A<string>._, A<string>._))
                    .Returns((IdentifierSet)null);
                searchWorkId = null;
                break;
        }

        // Act
        var result = await withLogger.Check(Digitised(), searchWorkId);

        // Assert
        result.Outcome.Should().Be(outcome);
        A.CallTo(logger).Where(call => call.Method.Name == "Log" && call.GetArgument<LogLevel>(0) == expected)
            .MustHaveHappenedOnceExactly();
        A.CallTo(logger).Where(call => call.Method.Name == "Log").MustHaveHappenedOnceExactly();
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
