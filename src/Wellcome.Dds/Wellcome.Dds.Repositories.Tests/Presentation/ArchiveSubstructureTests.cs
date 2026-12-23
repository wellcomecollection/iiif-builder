using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DlcsWebClient.Config;
using FakeItEasy;
using FluentAssertions;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Strings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.AssetDomain.DigitalObjects;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomainRepositories.Mets.Model;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Presentation;
using Xunit;
using AccessCondition = Wellcome.Dds.Common.AccessCondition;
using Range = IIIF.Presentation.V3.Range;

namespace Wellcome.Dds.Repositories.Tests.Presentation
{
    public class ArchiveSubstructureTests
    {
        private const string BNumber = "b20635151";
        private static readonly string[] Collections = { "GALTON", "PENROSE" };

        private readonly ICatalogue catalogue = A.Fake<ICatalogue>();

        private static Work MakeWork(string reference, params string[] partReferences) => new()
        {
            Id = "fhynkk4m",
            Title = "Letters",
            ReferenceNumber = reference,
            Parts = partReferences
                .Select((r, i) => new Work { Id = $"part{i}", Title = "Tyndall, John", ReferenceNumber = r })
                .ToArray()
        };

        private static IManifestation MakeManifestation(params string[] fileNames)
        {
            var manifestation = A.Fake<IManifestation>();
            var files = fileNames.Select((name, i) =>
            {
                var file = A.Fake<IPhysicalFile>();
                file.Id = $"PHYS_{i}";
                file.StorageIdentifier = $"{BNumber}_{name}";
                // a condition that isn't for IIIF gives a bare Canvas, which is all that's needed here
                file.AccessCondition = AccessCondition.Closed;
                return file;
            }).ToList();
            A.CallTo(() => manifestation.Identifier).Returns(BNumber);
            A.CallTo(() => manifestation.Type).Returns("Archive");
            A.CallTo(() => manifestation.ParentSectionMetadata).Returns(null);
            A.CallTo(() => manifestation.RootStructRange).Returns(new StructRange
            {
                Id = "LOG_0000", Type = "Archive", PhysicalFileIds = files.Select(f => f.Id).ToList()
            });
            manifestation.Sequence = files;
            return manifestation;
        }

        private static ArchiveSubstructure Match(Work work, params string[] fileNames) =>
            ArchiveSubstructure.Match(work, MakeManifestation(fileNames));

        [Fact]
        public void Files_Are_Matched_To_Parts_In_Catalogue_Order()
        {
            var work = MakeWork("GALTON/3/2/1", "GALTON/3/2/1/1", "GALTON/3/2/1/2", "GALTON/3/2/1/10");

            // file name order; leading zeros; a page that isn't a number; /1 was not photographed
            var result = Match(work, "galton_3_2_1_10_0001.JP2", "galton_3_2_1_10_0002a.JP2", "galton_03_02_01_02_0001.JP2");

            result.Reason.Should().BeNull();
            result.Parts.Select(p => p.Key).Should().Equal("galton_3_2_1_2", "galton_3_2_1_10");
            result.Parts[1].StorageIdentifiers.Should().Equal(
                "b20635151_galton_3_2_1_10_0001.JP2", "b20635151_galton_3_2_1_10_0002a.JP2");
        }

        [Fact]
        public void Files_Named_After_The_Work_Itself_Are_Allowed_But_Not_In_A_Range()
        {
            var work = MakeWork("GALTON/1", "GALTON/1/1", "GALTON/1/2");

            var result = Match(work, "galton_1_0001.JP2", "galton_1_1_0001.JP2", "galton_1_2_0001.JP2");

            result.Parts.SelectMany(p => p.StorageIdentifiers).Should().Equal(
                "b20635151_galton_1_1_0001.JP2", "b20635151_galton_1_2_0001.JP2");
        }

        [Theory]
        [InlineData("one file belongs to nothing", "galton_1_1_0001.JP2", "galton_1_2_0001.JP2", "galton_1_3_0001.JP2")]
        [InlineData("only one part has files", "galton_1_1_0001.JP2", "galton_1_1_0002.JP2")]
        [InlineData("all named after the work", "galton_1_0001.JP2", "galton_1_0002.JP2")]
        [InlineData("page numbers only", "0001.jp2", "0002.jp2")]
        [InlineData("no page number", "galton_1_1.JP2", "galton_1_2.JP2")]
        [InlineData("only separators", "___.JP2", "_.JP2")]
        [InlineData("no files at all")]
        public void Anything_Else_Is_No_Match(string because, params string[] fileNames)
        {
            var result = Match(MakeWork("GALTON/1", "GALTON/1/1", "GALTON/1/2"), fileNames);

            result.Parts.Should().BeEmpty(because);
            result.Reason.Should().NotBeNullOrEmpty();
        }

        [Fact]
        public void B_Number_File_Names_Do_Not_Match()
        {
            var manifestation = MakeManifestation("x");
            manifestation.Sequence![0].StorageIdentifier = "b20635151_0001.jp2";

            ArchiveSubstructure.Match(MakeWork("GALTON/1", "GALTON/1/1", "GALTON/1/2"), manifestation)
                .Parts.Should().BeEmpty();
        }

        [Fact]
        public void Null_File_Names_And_References_Do_Not_Match_Each_Other()
        {
            var manifestation = MakeManifestation("x");
            manifestation.Sequence![0].StorageIdentifier = null;

            ArchiveSubstructure.Match(MakeWork(null, null, "GALTON/1/1", "GALTON/1/2"), manifestation)
                .Parts.Should().BeEmpty();
        }

        [Fact]
        public void Parts_Without_Reference_Numbers_Are_Ignored()
        {
            Match(MakeWork("GALTON/1", null, "", "GALTON/1/1", "GALTON/1/2"), "galton_1_1_1.JP2", "galton_1_2_1.JP2")
                .Parts.Should().HaveCount(2);
            Match(MakeWork("GALTON/1", null, null), "galton_1_1_1.JP2").Parts.Should().BeEmpty();
        }

        [Fact]
        public void Two_Parts_With_The_Same_Reference_Are_No_Match()
        {
            Match(MakeWork("GALTON/1", "GALTON/1/1", "GALTON/1/01", "GALTON/1/2"), "galton_1_1_1.JP2", "galton_1_2_1.JP2")
                .Parts.Should().BeEmpty();
        }

        [Fact]
        public void Work_Whose_Reference_Is_Itself_A_Range()
        {
            Match(MakeWork("RAMC/380/3/1-9", "RAMC/380/3/10"), "ramc_380_3_1_9_0001.JP2").Parts.Should().BeEmpty();
        }

        [Theory]
        [InlineData("GALTON/1", true)]
        [InlineData("penrose/2/35/4", true)]
        [InlineData("GALTONX/1", false)]
        [InlineData("PP/CRI/E/1", false)]
        [InlineData(null, false)]
        public void Applies_Only_To_Configured_Collections(string reference, bool expected)
        {
            ArchiveSubstructure.AppliesTo(MakeWork(reference, "X/1"), Collections).Should().Be(expected);
            ArchiveSubstructure.AppliesTo(MakeWork(reference, "X/1"), Array.Empty<string>()).Should().BeFalse();
            ArchiveSubstructure.AppliesTo(MakeWork(reference), Collections).Should().BeFalse();
        }

        [Fact]
        public void Only_Letter_Ranges_Can_Be_Replaced()
        {
            static Range Labelled(string label) => new() { Label = new LanguageMap("none", label) };

            ArchiveSubstructure.CanReplace(null).Should().BeTrue();
            ArchiveSubstructure.CanReplace(new List<Range> { Labelled("Letter"), Labelled("Letter") }).Should().BeTrue();
            ArchiveSubstructure.CanReplace(new List<Range> { Labelled("Letter"), Labelled("Cover") }).Should().BeFalse();
            ArchiveSubstructure.CanReplace(new List<Range> { new() }).Should().BeFalse();
            var nested = Labelled("Letter");
            nested.Items = new List<IStructuralLocation> { Labelled("Letter") };
            ArchiveSubstructure.CanReplace(new List<Range> { nested }).Should().BeFalse();
        }

        // The whole build

        private async Task<Manifest> Build(Work work, IManifestation manifestation, string collections = "GALTON,PENROSE")
        {
            var ddsOptions = Options.Create(new DdsOptions
            {
                LinkedDataDomain = "https://test",
                WellcomeCollectionApi = "https://test.api",
                ApiWorkTemplate = "https://test.api/works",
                UseDlcsForThumbSizes = false,
                ArchiveSubstructureCollections = collections
            });
            var dlcsOptions = Options.Create(new DlcsOptions { ResourceEntryPoint = "https://dlcs/" });
            var identity = new DdsIdentity
            {
                Value = BNumber,
                LowerCaseValue = BNumber,
                PackageIdentifier = BNumber,
                PackageIdentifierPathElementSafe = BNumber,
                PathElementSafe = BNumber,
                Source = Source.Sierra,
                Generator = Generator.Goobi,
                Level = "package"
            };
            var identityService = A.Fake<IIdentityService>();
            A.CallTo(() => identityService.GetIdentity(A<string>._)).Returns(identity);
            var metsRepository = A.Fake<IMetsRepository>();
            A.CallTo(() => metsRepository.GetAsync(A<DdsIdentity>._)).Returns(manifestation);
            var dds = A.Fake<IDds>();
            A.CallTo(() => dds.GetManifestationMetadata(A<DdsIdentity>._)).Returns(
                new ManifestationMetadata(identity, new List<Manifestation>(), new List<Metadata>()));
            var builder = new IIIFBuilder(dds, metsRepository, A.Fake<IDigitalObjectRepository>(), catalogue,
                ddsOptions, dlcsOptions, new UriPatterns(ddsOptions), new NullLogger<IIIFBuilder>(),
                new ThumbnailSizeDecorator(new ExternalIIIFReader(
                    new NullLogger<ExternalIIIFReader>(), new HttpClient(), dlcsOptions)),
                identityService);

            var results = await builder.BuildAllManifestations(identity, work);

            results.Message.Should().BeNull();
            var result = results.Should().ContainSingle().Subject;
            result.Message.Should().BeNull();
            result.Outcome.Should().Be(BuildOutcome.Success);
            return (Manifest) result.IIIFResource;
        }

        private static readonly string[] TwoLetters =
            { "galton_1_10_0001.JP2", "galton_1_10_0002.JP2", "galton_1_2_0001.JP2" };

        [Fact]
        public async Task Build_Makes_Ranges_With_The_Metadata_Of_The_Parts()
        {
            var work = MakeWork("GALTON/1", "GALTON/1/2", "GALTON/1/10");
            work.Parts![1].Title = "Proof of <i>Natural Inheritance</i>";
            A.CallTo(() => catalogue.GetDescendantWorks("fhynkk4m", A<int>._, A<CancellationToken>._)).Returns(new[]
            {
                new Work { Id = "below", ReferenceNumber = "GALTON/1/10/1", PhysicalDescription = "not a direct part" },
                new Work { Id = "part1", ReferenceNumber = "GALTON/1/10", PhysicalDescription = "1 item" }
            });

            var manifest = await Build(work, MakeManifestation(TwoLetters));

            manifest.Structures!.Select(r => r.Id).Should().Equal(
                "https://test/presentation/b20635151/ranges/galton_1_2",
                "https://test/presentation/b20635151/ranges/galton_1_10");
            manifest.Structures.Select(r => r.Label!["none"].Single()).Should().Equal(
                "Tyndall, John (GALTON/1/2)", "Proof of Natural Inheritance (GALTON/1/10)");
            var range = manifest.Structures[1];
            range.Homepage!.Single().Id.Should().Contain("part1");
            range.Metadata!.Select(m => m.Value.Values.Single().Single()).Should().Equal("GALTON/1/10", "1 item");
            // The Canvases don't move, and the Ranges refer to them
            var canvasIds = manifest.Items!.Select(c => c.Id).ToList();
            canvasIds.Select(id => id!.Split('/').Last()).Should().Equal(TwoLetters.Select(f => $"{BNumber}_{f}"));
            range.Items!.Cast<Canvas>().Select(c => c.Id).Should().Equal(canvasIds.Take(2));
        }

        [Fact]
        public async Task Build_Keeps_Ranges_When_The_Metadata_Request_Fails()
        {
            A.CallTo(() => catalogue.GetDescendantWorks(A<string>._, A<int>._, A<CancellationToken>._))
                .Throws(new TaskCanceledException());

            var manifest = await Build(MakeWork("GALTON/1", "GALTON/1/2", "GALTON/1/10"), MakeManifestation(TwoLetters));

            manifest.Structures.Should().HaveCount(2);
            manifest.Structures!.Should().OnlyContain(r => r.Metadata!.Count == 1 && r.Homepage!.Count == 1);
        }

        [Theory]
        [InlineData("GALTON/1", "", "galton_1_2_0001.JP2", "galton_1_10_0001.JP2")]
        [InlineData("PP/CRI", "GALTON,PENROSE", "galton_1_2_0001.JP2", "galton_1_10_0001.JP2")]
        [InlineData("GALTON/1", "GALTON,PENROSE", "galton_1_2_0001.JP2", "something_else.JP2")]
        public async Task Build_Without_A_Match_Is_Unchanged_And_Makes_No_Requests(
            string reference, string collections, params string[] fileNames)
        {
            var manifest = await Build(
                MakeWork(reference, "GALTON/1/2", "GALTON/1/10"), MakeManifestation(fileNames), collections);

            manifest.Structures.Should().BeNull();
            manifest.Items.Should().HaveCount(2);
            A.CallTo(catalogue).MustNotHaveHappened();
        }
    }
}
