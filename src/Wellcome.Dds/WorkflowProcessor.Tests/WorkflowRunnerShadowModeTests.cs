using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds;
using Wellcome.Dds.AssetDomain.Dlcs.Ingest;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomain.Workflow;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Pdf;
using Xunit;

namespace WorkflowProcessor.Tests
{
    /// <summary>
    /// Dds:IdentifiersApiMode. In Shadow the runner hands the work the catalogue search gave to the
    /// identity cross-check, which logs. In Off, the default, it does not, and nothing else differs.
    /// </summary>
    public class WorkflowRunnerShadowModeTests
    {
        private const string SearchWorkId = "a2239muq";

        private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
        private readonly IDds dds = A.Fake<IDds>();
        private readonly IIIIFBuilder iiifBuilder = A.Fake<IIIIFBuilder>();
        private readonly IIdentityCrossCheck crossCheck = A.Fake<IIdentityCrossCheck>();

        public WorkflowRunnerShadowModeTests()
        {
            CatalogueSearchGives(new Work { Id = SearchWorkId });
            A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._, A<CancellationToken>._))
                .Returns(new IdentityCrossCheckResult("b30074976") { Outcome = IdentityCrossCheckOutcome.Disagree });
        }

        private void CatalogueSearchGives(Work work)
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30074976")).Returns(work);
        }

        private WorkflowRunner GetSut(IdentifiersApiMode mode)
        {
            return new WorkflowRunner(
                A.Fake<IIngestJobRegistry>(),
                Options.Create(new RunnerOptions()),
                new NullLogger<WorkflowRunner>(),
                dds,
                iiifBuilder,
                A.Fake<IMetsRepository>(),
                Options.Create(new DdsOptions { IdentifiersApiMode = mode }),
                catalogue,
                null, // no bucket writer: these builds have nothing to write
                null,
                A.Fake<ICacheInvalidationPathPublisher>(),
                null,
                new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions())),
                A.Fake<IPdfThumbnailService>(),
                crossCheck);
        }

        private static WorkflowJob Job(RunnerOptions options) => new WorkflowJob
        {
            Identifier = "b30074976",
            WorkflowOptions = options.ToInt32()
        };

        private void CrossCheckShouldHaveHappenedOnceWith(string searchWorkId)
        {
            A.CallTo(() => crossCheck.Check(
                    A<DdsIdentity>.That.Matches(i => i.PackageIdentifier == "b30074976"),
                    searchWorkId,
                    A<CancellationToken>._))
                .MustHaveHappenedOnceExactly();
        }

        [Fact]
        public async Task Shadow_Mode_Cross_Checks_When_Refreshing_Manifestations()
        {
            // Arrange
            var job = Job(new RunnerOptions { RefreshFlatManifestations = true });

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            CrossCheckShouldHaveHappenedOnceWith(SearchWorkId);
        }

        [Theory]
        [InlineData(false, true)] // as a rebuild from the dashboard
        [InlineData(true, true)]  // as a workflow message
        public async Task Shadow_Mode_Cross_Checks_Once_When_Rebuilding(bool refresh, bool rebuild)
        {
            // Arrange - a build that builds nothing, so there is nothing to write to S3
            var job = Job(new RunnerOptions { RefreshFlatManifestations = refresh, RebuildIIIF = rebuild });
            A.CallTo(() => iiifBuilder.BuildAllManifestations(A<DdsIdentity>._, A<Work>._))
                .Returns(new MultipleBuildResult("b30074976"));

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            job.Error.Should().BeNull();
            CrossCheckShouldHaveHappenedOnceWith(SearchWorkId);
        }

        [Fact]
        public async Task Shadow_Mode_Cross_Checks_With_No_Work_When_The_Search_Gives_None()
        {
            // Arrange
            CatalogueSearchGives(null);
            var job = Job(new RunnerOptions { RefreshFlatManifestations = true });

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            CrossCheckShouldHaveHappenedOnceWith(null);
        }

        [Fact]
        public async Task The_Result_Of_The_Cross_Check_Changes_Nothing_About_The_Job()
        {
            // Arrange - the cross-check disagrees with the search
            var jobInShadow = Job(new RunnerOptions { RefreshFlatManifestations = true });
            var jobWhenOff = Job(new RunnerOptions { RefreshFlatManifestations = true });

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(jobInShadow);
            await GetSut(IdentifiersApiMode.Off).ProcessJob(jobWhenOff);

            // Assert
            jobInShadow.Error.Should().BeNull();
            jobInShadow.Finished.Should().BeTrue();
            jobInShadow.Error.Should().Be(jobWhenOff.Error);
            jobInShadow.Finished.Should().Be(jobWhenOff.Finished);
            A.CallTo(() => dds.RefreshManifestations(A<DdsIdentity>._, A<Work>.That.Matches(w => w.Id == SearchWorkId)))
                .MustHaveHappenedTwiceExactly();
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Off_Does_Not_Cross_Check(bool refresh, bool rebuild)
        {
            // Arrange
            var job = Job(new RunnerOptions { RefreshFlatManifestations = refresh, RebuildIIIF = rebuild });

            // Act
            await GetSut(IdentifiersApiMode.Off).ProcessJob(job);

            // Assert
            A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._, A<CancellationToken>._))
                .MustNotHaveHappened();
        }

        [Theory]
        [InlineData(IdentifiersApiMode.Off)]
        [InlineData(IdentifiersApiMode.Shadow)]
        public async Task The_Catalogue_Is_Asked_Again_For_The_Rebuild_Only_If_The_First_Answer_Was_No_Work(IdentifiersApiMode mode)
        {
            // Arrange - as on main: one search when it finds the work, a second when the first found none
            var options = new RunnerOptions { RefreshFlatManifestations = true, RebuildIIIF = true };
            A.CallTo(() => iiifBuilder.BuildAllManifestations(A<DdsIdentity>._, A<Work>._))
                .Returns(new MultipleBuildResult("b30074976"));

            // Act
            await GetSut(mode).ProcessJob(Job(options));

            // Assert
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30074976")).MustHaveHappenedOnceExactly();

            // Arrange
            Fake.ClearRecordedCalls(catalogue);
            CatalogueSearchGives(null);

            // Act
            await GetSut(mode).ProcessJob(Job(options));

            // Assert
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30074976")).MustHaveHappenedTwiceExactly();
        }

        [Fact]
        public void Off_Is_The_Default()
        {
            new DdsOptions().IdentifiersApiMode.Should().Be(IdentifiersApiMode.Off);
        }
    }
}
