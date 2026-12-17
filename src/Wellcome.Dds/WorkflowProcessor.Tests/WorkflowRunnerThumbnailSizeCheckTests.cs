using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using FakeItEasy;
using FluentAssertions;
using IIIF.Presentation.V3;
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
using Wellcome.Dds.Repositories.Presentation;
using Xunit;
using Version = IIIF.Presentation.Version;

namespace WorkflowProcessor.Tests
{
    /// <summary>
    /// The builder records a thumbnail size check on each Manifest it compares with the DLCS
    /// (Dds:UseDlcsForThumbSizes); the runner stores those for the dashboard after writing the IIIF.
    /// </summary>
    public class WorkflowRunnerThumbnailSizeCheckTests
    {
        private readonly IIIIFBuilder iiifBuilder = A.Fake<IIIIFBuilder>();
        private readonly IThumbnailSizeCheckStore store = A.Fake<IThumbnailSizeCheckStore>();

        private WorkflowRunner GetSut()
        {
            var ddsOptions = Options.Create(new DdsOptions { PresentationContainer = "presentation" });
            var catalogue = A.Fake<ICatalogue>();
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(A<string>._)).Returns(new Work { Id = "a2239muq" });
            return new WorkflowRunner(
                A.Fake<IIngestJobRegistry>(),
                Options.Create(new RunnerOptions()),
                new NullLogger<WorkflowRunner>(),
                A.Fake<IDds>(),
                iiifBuilder,
                A.Fake<IMetsRepository>(),
                ddsOptions,
                catalogue,
                new BucketWriter(new NullLogger<BucketWriter>(), A.Fake<IAmazonS3>(), ddsOptions),
                null,
                A.Fake<ICacheInvalidationPathPublisher>(),
                null,
                new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions())),
                A.Fake<IPdfThumbnailService>(),
                A.Fake<IIdentityCrossCheck>(),
                store);
        }

        private static BuildResult Built(string id, BuildOutcome outcome, ThumbnailSizeCheck? check) =>
            new(id, Version.V3)
            {
                Outcome = outcome,
                IIIFResource = new Manifest { Id = $"https://iiif.wellcomecollection.org/presentation/{id}" },
                ThumbnailSizeCheck = check
            };

        [Fact]
        public async Task A_rebuild_stores_the_check_of_each_Manifest_built()
        {
            // Arrange - a three-volume work: two volumes compared with the DLCS, one whose build failed,
            // and the Collection, which has no check
            var checked1 = new ThumbnailSizeCheck { Manifestation = "b30777537_0001", Images = 26, SizesDiffer = 2 };
            var checked2 = new ThumbnailSizeCheck { Manifestation = "b30777537_0002", Images = 26 };
            var failed = new ThumbnailSizeCheck { Manifestation = "b30777537_0003", Images = 24 };
            var results = new MultipleBuildResult("b30777537");
            results.Add(new BuildResult("b30777537", Version.V3)
            {
                Outcome = BuildOutcome.Success,
                IIIFResource = new Collection { Id = "https://iiif.wellcomecollection.org/presentation/b30777537" }
            });
            results.Add(Built("b30777537_0001", BuildOutcome.Success, checked1));
            results.Add(Built("b30777537_0002", BuildOutcome.Success, checked2));
            results.Add(Built("b30777537_0003", BuildOutcome.Failure, failed));
            A.CallTo(() => iiifBuilder.BuildAllManifestations(A<DdsIdentity>._, A<Work>._)).Returns(results);
            A.CallTo(() => iiifBuilder.BuildLegacyManifestations(A<DdsIdentity>._, A<System.Collections.Generic.IEnumerable<BuildResult>>._))
                .Returns(new MultipleBuildResult("b30777537"));
            var job = new WorkflowJob
            {
                Identifier = "b30777537",
                WorkflowOptions = new RunnerOptions { RebuildIIIF = true }.ToInt32()
            };

            // Act
            await GetSut().ProcessJob(job);

            // Assert
            A.CallTo(() => store.Save(checked1, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
            A.CallTo(() => store.Save(checked2, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
            A.CallTo(() => store.Save(failed, A<CancellationToken>._)).MustNotHaveHappened();
            A.CallTo(() => store.Save(A<ThumbnailSizeCheck>._, A<CancellationToken>._)).MustHaveHappenedTwiceExactly();
        }

        [Fact]
        public async Task A_rebuild_with_the_setting_off_stores_nothing()
        {
            // Arrange - with Dds:UseDlcsForThumbSizes off the builder makes no checks
            var results = new MultipleBuildResult("b30074976");
            results.Add(Built("b30074976", BuildOutcome.Success, null));
            A.CallTo(() => iiifBuilder.BuildAllManifestations(A<DdsIdentity>._, A<Work>._)).Returns(results);
            A.CallTo(() => iiifBuilder.BuildLegacyManifestations(A<DdsIdentity>._, A<System.Collections.Generic.IEnumerable<BuildResult>>._))
                .Returns(new MultipleBuildResult("b30074976"));
            var job = new WorkflowJob
            {
                Identifier = "b30074976",
                WorkflowOptions = new RunnerOptions { RebuildIIIF = true }.ToInt32()
            };

            // Act
            await GetSut().ProcessJob(job);

            // Assert
            job.Error.Should().BeNull();
            A.CallTo(() => store.Save(A<ThumbnailSizeCheck>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
    }
}
