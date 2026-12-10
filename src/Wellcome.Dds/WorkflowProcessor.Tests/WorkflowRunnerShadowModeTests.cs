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
using Wellcome.Dds.Repositories.Pdf;
using Xunit;

namespace WorkflowProcessor.Tests
{
    /// <summary>
    /// Dds:IdentifiersApiMode = Shadow: the runner cross-checks the work the catalogue search gave
    /// against the identifier registry, and puts anything other than agreement on the job.
    /// </summary>
    public class WorkflowRunnerShadowModeTests
    {
        private const string SearchWorkId = "a2239muq";

        private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
        private readonly IDds dds = A.Fake<IDds>();
        private readonly IIdentityCrossCheck crossCheck = A.Fake<IIdentityCrossCheck>();

        public WorkflowRunnerShadowModeTests()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30074976")).Returns(new Work { Id = SearchWorkId });
            CrossCheckGives(IdentityCrossCheckOutcome.Agree);
        }

        private void CrossCheckGives(IdentityCrossCheckOutcome outcome)
        {
            A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._))
                .Returns(new IdentityCrossCheckResult("b30074976") { Outcome = outcome, SourceBorneOut = true });
        }

        private WorkflowRunner GetSut(IdentifiersApiMode mode)
        {
            return new WorkflowRunner(
                A.Fake<IIngestJobRegistry>(),
                Options.Create(new RunnerOptions()),
                new NullLogger<WorkflowRunner>(),
                dds,
                null,
                A.Fake<IMetsRepository>(),
                Options.Create(new DdsOptions { IdentifiersApiMode = mode }),
                catalogue,
                null,
                null,
                A.Fake<ICacheInvalidationPathPublisher>(),
                null,
                new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions())),
                A.Fake<IPdfThumbnailService>(),
                crossCheck);
        }

        // A job that needs the work from the catalogue and nothing else
        private static WorkflowJob Job() => new WorkflowJob
        {
            Identifier = "b30074976",
            WorkflowOptions = new RunnerOptions { RefreshFlatManifestations = true }.ToInt32()
        };

        [Fact]
        public async Task Shadow_Mode_Cross_Checks_The_Package_With_The_Work_The_Search_Gave()
        {
            // Arrange
            var job = Job();

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            A.CallTo(() => crossCheck.Check(
                    A<DdsIdentity>.That.Matches(i => i.PackageIdentifier == "b30074976"), SearchWorkId))
                .MustHaveHappenedOnceExactly();
        }

        [Fact]
        public async Task Agreement_Leaves_The_Job_Without_An_Error()
        {
            // Arrange
            var job = Job();

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            job.Error.Should().BeNull();
            job.Finished.Should().BeTrue();
        }

        [Theory]
        [InlineData(IdentityCrossCheckOutcome.Disagree)]
        [InlineData(IdentityCrossCheckOutcome.RegistryOnly)]
        [InlineData(IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow)]
        [InlineData(IdentityCrossCheckOutcome.SearchOnlyNoWorkAtCanonicalId)]
        [InlineData(IdentityCrossCheckOutcome.Neither)]
        [InlineData(IdentityCrossCheckOutcome.Error)]
        public async Task Anything_Other_Than_Agreement_Is_Put_On_The_Job(IdentityCrossCheckOutcome outcome)
        {
            // Arrange
            CrossCheckGives(outcome);
            var job = Job();

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            job.Error.Should().StartWith("Identity cross-check: " + outcome);
            job.Finished.Should().BeTrue("the job itself has not failed");
            A.CallTo(() => dds.RefreshManifestations(A<DdsIdentity>._, A<Work>._)).MustHaveHappened();
        }

        [Fact]
        public async Task The_Message_Is_The_Same_For_Every_Job_With_That_Outcome()
        {
            // so that the dashboard's count of matching errors groups them
            var one = new IdentityCrossCheckResult("b30074976")
            {
                Outcome = IdentityCrossCheckOutcome.Disagree, SearchWorkId = "aaaaaaaa", RegistryWorkId = "bbbbbbbb"
            };
            var another = new IdentityCrossCheckResult("PPCRI/A/1")
            {
                Outcome = IdentityCrossCheckOutcome.Disagree, SearchWorkId = "cccccccc", RegistryWorkId = "dddddddd"
            };

            one.GetJobMessage().Should().Be(another.GetJobMessage());
            await Task.CompletedTask;
        }

        [Fact]
        public async Task A_Job_That_Already_Has_An_Error_Keeps_It()
        {
            // Arrange - the job fails for its own reasons after the work has been found
            CrossCheckGives(IdentityCrossCheckOutcome.Disagree);
            A.CallTo(() => dds.RefreshManifestations(A<DdsIdentity>._, A<Work>._))
                .ThrowsAsync(new System.InvalidOperationException("the database is on fire"));
            var job = Job();

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            job.Error.Should().StartWith("the database is on fire");
            job.Error.Should().Contain("Identity cross-check: Disagree");
        }

        [Fact]
        public async Task Agreement_With_A_Source_That_Is_Not_Borne_Out_Is_Put_On_The_Job()
        {
            // Arrange
            A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._))
                .Returns(new IdentityCrossCheckResult("b30074976")
                {
                    Outcome = IdentityCrossCheckOutcome.Agree, SourceBorneOut = false
                });
            var job = Job();

            // Act
            await GetSut(IdentifiersApiMode.Shadow).ProcessJob(job);

            // Assert
            job.Error.Should().StartWith("Identity cross-check: Agree, but");
        }

        [Fact]
        public async Task Off_Does_Not_Cross_Check()
        {
            // Arrange
            CrossCheckGives(IdentityCrossCheckOutcome.Disagree);
            var job = Job();

            // Act
            await GetSut(IdentifiersApiMode.Off).ProcessJob(job);

            // Assert
            A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._)).MustNotHaveHappened();
            job.Error.Should().BeNull();
        }

        [Fact]
        public void Off_Is_The_Default()
        {
            new DdsOptions().IdentifiersApiMode.Should().Be(IdentifiersApiMode.Off);
        }
    }
}
