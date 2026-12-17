using System;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Test.Helpers;
using Wellcome.Dds.AssetDomain.Dlcs.Ingest;
using Wellcome.Dds.AssetDomain.Workflow;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Wellcome.Dds.Repositories.Pdf;
using Wellcome.Dds.Repositories.Presentation;
using Xunit;

namespace WorkflowProcessor.Tests
{
    public class WorkflowRunnerTests
    {
        private readonly IIngestJobRegistry ingestJobRegistry;
        private readonly ICatalogue catalogue;
        private readonly WorkflowRunner sut;

        public WorkflowRunnerTests()
        {
            var runnerOptions = new RunnerOptions
            {
                RegisterImages = true
            };
            var ddsOptions = new DdsOptions
            {
            };
            var runnerOptionsInst = Options.Create(runnerOptions);
            var ddsOptionsInst = Options.Create(ddsOptions);
            
            ingestJobRegistry = A.Fake<IIngestJobRegistry>();
            catalogue = A.Fake<ICatalogue>();
            var identityService = new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions()));
            sut = new WorkflowRunner(
                ingestJobRegistry, 
                runnerOptionsInst, 
                new NullLogger<WorkflowRunner>(),
                null, 
                null, 
                null, 
                ddsOptionsInst,
                catalogue,
                null,
                null, 
                A.Fake<ICacheInvalidationPathPublisher>(), 
                null,
                identityService,
                A.Fake<IPdfThumbnailService>(),
                A.Fake<IIdentityCrossCheck>(),
                A.Fake<IThumbnailSizeCheckStore>());
        }
        
        [Fact]
        public async Task ProcessJob_CallsRegisterImage_IfRegisterImagesTrue()
        {
            // Arrange
            var job = new WorkflowJob{ Identifier = "b33240516"};
            var identity = IdentityHelper.GetSimpleTestBNumber("b33240516");
            
            // Act
            await sut.ProcessJob(job);
            
            // Assert
            A.CallTo(() => ingestJobRegistry.RegisterImages(identity, false)).MustHaveHappened();
        }
        
        [Fact]
        public async Task ProcessJob_SetsDlcsProperties_FromReturnedBatch()
        {
            // Arrange
            var job = new WorkflowJob{ Identifier = "b33240516"};
            var identity = IdentityHelper.GetSimpleTestBNumber("b33240516");
            var jobs = new []
            {
                new DlcsIngestJob("4") {Id = 4}, new DlcsIngestJob("1") {Id = 1},
            };
            A.CallTo(() => ingestJobRegistry.RegisterImages(identity, false)).Returns(jobs);
            
            // Act
            await sut.ProcessJob(job);
            
            // Assert
            job.FirstDlcsJobId.Should().Be(4);
            job.DlcsJobCount.Should().Be(2);
        }
        
        [Fact]
        public async Task ProcessJob_SetsTimingProperties()
        {
            // Arrange
            var job = new WorkflowJob{ Identifier = "b33240516"};
            
            // Act
            await sut.ProcessJob(job);
            
            // Assert
            job.Taken.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
            job.TotalTime.Should().BeGreaterThan(0);
        }
        
        [Fact]
        public async Task ProcessJob_HandlesNullBatch()
        {
            // Arrange
            var job = new WorkflowJob{ Identifier = "b33240516"};
            var identity = IdentityHelper.GetSimpleTestBNumber("b33240516");
            A.CallTo(() => ingestJobRegistry.RegisterImages(identity, false)).Returns((DlcsIngestJob[])null);
            
            // Act
            await sut.ProcessJob(job);
            
            // Assert
            job.FirstDlcsJobId.Should().Be(0);
            job.DlcsJobCount.Should().Be(0);
        }
        
        [Fact]
        public async Task ProcessJob_HandlesEmptyBatch()
        {
            // Arrange
            var job = new WorkflowJob{ Identifier = "b33240516"};
            var identity = IdentityHelper.GetSimpleTestBNumber("b33240516");
            var jobs = new DlcsIngestJob [0];
                
            A.CallTo(() => ingestJobRegistry.RegisterImages(identity, false)).Returns(jobs);
            
            // Act
            await sut.ProcessJob(job);
            
            // Assert
            job.FirstDlcsJobId.Should().Be(0);
            job.DlcsJobCount.Should().Be(0);
        }

        [Fact]
        public async Task ProcessJob_LooksUpCatalogueByPackageIdentifier_ForVolumeLevelJob()
        {
            // Arrange - a job keyed by a volume id, as recorded when Goobi sent b30454785_0001
            var job = new WorkflowJob
            {
                Identifier = "b30454785_0001",
                WorkflowOptions = new RunnerOptions { RefreshFlatManifestations = true, RebuildIIIF = true }.ToInt32()
            };

            // Act
            await sut.ProcessJob(job);

            // Assert - the catalogue only knows the work by its b number
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30454785")).MustHaveHappened();
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30454785_0001")).MustNotHaveHappened();
        }
    }
}