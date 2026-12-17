using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DlcsWebClient.Config;
using FakeItEasy;
using FluentAssertions;
using IIIF;
using IIIF.ImageApi.V2;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Annotation;
using IIIF.Presentation.V3.Content;
using IIIF.Serialisation;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.AssetDomain.DigitalObjects;
using Wellcome.Dds.AssetDomain.Dlcs;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomainRepositories.Mets;
using Wellcome.Dds.AssetDomainRepositories.Storage.FileSystem;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Presentation;
using Xunit;

namespace Wellcome.Dds.Repositories.Tests.Presentation
{
    public class ThumbnailSizeCheckTests
    {
        private const string Host = "https://iiif.wellcomecollection.org";
        private const string NamedQuery = "https://dlcs.test/iiif-resource/wellcome/manifest/{0}/{1}";

        private readonly IOptions<DdsOptions> ddsOptions = Options.Create(new DdsOptions
        {
            LinkedDataDomain = Host,
            WellcomeCollectionApi = "https://api.wellcomecollection.org",
            ApiWorkTemplate = "https://api.wellcomecollection.org/catalogue/v2/works",
            UseDlcsForThumbSizes = false // predicted sizes only
        });

        private readonly IOptions<DlcsOptions> dlcsOptions = Options.Create(new DlcsOptions
        {
            ResourceEntryPoint = Host + "/",
            SizeModel = DlcsSizeModel.Explicit,
            // so that an open image whose METS doesn't permit wholeImageHighResAsJpg has a size limit
            RestrictedDownloadMaxWidth = 1000,
            SkeletonNamedQueryTemplate = NamedQuery,
            CustomerDefaultSpace = 5
        });

        private static Size S(int w, int h) => new(w, h);

        // ----- The live check predicts what the builder writes -----

        [Theory]
        [InlineData("b30074976", true)]  // open, CC-BY
        [InlineData("b30777537", true)]  // open, three volumes
        [InlineData("b17523552", true)]  // open, PDM
        [InlineData("b16677298", false)] // clinical: no thumbnails
        [InlineData("b18530692", false)] // restricted: no thumbnails
        public async Task The_live_prediction_is_the_thumbnail_sizes_the_builder_writes(string package, bool hasThumbnails)
        {
            var written = await PredictedAndWritten(FixtureDirectory, package);

            written.Should().NotBeEmpty();
            foreach (var (id, predicted, built) in written)
            {
                predicted.Should().Equal(built, $"the live check predicts what the builder wrote in {id}");
                (built.Count > 0).Should().Be(hasThumbnails, id);
            }
        }

        [Fact]
        public async Task The_live_prediction_applies_the_size_limit_as_the_builder_does()
        {
            // The open book's METS, but In copyright and with no player options (which would decide first): that
            // licence doesn't permit wholeImageHighResAsJpg, so the DLCS limits the image
            // (RestrictedDownloadMaxWidth) and makes no thumbnails larger than the limit
            var directory = Directory.CreateTempSubdirectory("thumb-size-check-").FullName;
            try
            {
                var mets = await File.ReadAllTextAsync(Path.Combine(FixtureDirectory, "b30074976.xml"));
                const string licence = "<mods:accessCondition type=\"dz\">CC-BY</mods:accessCondition>";
                const string playerOptions = "<mods:accessCondition type=\"player\">63</mods:accessCondition>";
                mets.Should().Contain(licence).And.Contain(playerOptions);
                await File.WriteAllTextAsync(Path.Combine(directory, "b30074976.xml"), mets
                    .Replace(licence, "<mods:accessCondition type=\"dz\">In copyright</mods:accessCondition>")
                    .Replace(playerOptions, ""));

                var limited = await PredictedAndWritten(directory, "b30074976");
                var open = await PredictedAndWritten(FixtureDirectory, "b30074976");

                var (_, predicted, built) = limited.Single();
                predicted.Should().Equal(built);
                predicted.Should().NotEqual(open.Single().Predicted, "the limit removes the larger thumbnails");
                predicted.SelectMany(p => p.Sizes.Split(' '))
                    .Select(size => size.Split(',').Select(int.Parse).Max())
                    .Should().OnlyContain(side => side <= 1000);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static string FixtureDirectory =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FileSystemMetsFixtures");

        /// <summary>
        /// For each Manifest built from the METS in this directory: the live check's prediction for each image,
        /// and the thumbnail sizes the builder wrote, as (asset, "w,h w,h ...").
        /// </summary>
        private async Task<List<(string Id, List<(string Asset, string Sizes)> Predicted, List<(string Asset, string Sizes)> Built)>>
            PredictedAndWritten(string directory, string package)
        {
            var identityService = new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions()));
            var metsRepository = new MetsRepository(
                new FileSystemWorkStorageFactory(directory), new NullLogger<MetsRepository>(), ddsOptions, identityService);
            var builder = MakeBuilder(metsRepository, identityService);
            var checker = new LiveThumbnailSizeChecker(metsRepository,
                new ExternalIIIFReader(new NullLogger<ExternalIIIFReader>(), new HttpClient(), dlcsOptions), dlcsOptions);

            var built = await builder.BuildAllManifestations(identityService.GetIdentity(package), WorkFor(package));
            var result = new List<(string, List<(string, string)>, List<(string, string)>)>();
            foreach (var buildResult in built.Where(r => r.IIIFResource is Manifest))
            {
                var manifest = (Manifest)buildResult.IIIFResource!;
                var written = manifest.Items!
                    .Select(c => c.Thumbnail?.FirstOrDefault()?.Service?.OfType<ImageService2>().FirstOrDefault())
                    .Where(s => s != null)
                    .Select(s => (s!.Id!.Split('/')[^1], ThumbnailSizeComparison.Format(s.Sizes)))
                    .ToList();
                var mets = (IManifestation)(await metsRepository.GetAsync(identityService.GetIdentity(buildResult.Id)))!;
                var predicted = checker.Predict(mets)
                    .Select(p => (p.Asset, ThumbnailSizeComparison.Format(p.Expected)))
                    .ToList();
                result.Add((buildResult.Id, predicted, written));
            }
            return result;
        }

        // ----- Live comparison -----

        [Fact]
        public void A_live_comparison_counts_each_kind_of_difference()
        {
            var predicted = new List<(string, List<Size>)>
            {
                ("same.jp2", new List<Size> { S(100, 150), S(200, 300) }),
                ("sizes.jp2", new List<Size> { S(100, 150), S(200, 300) }),
                ("count.jp2", new List<Size> { S(100, 150), S(200, 300) }),
                ("missing.jp2", new List<Size> { S(100, 150) })
            };
            var actual = new Dictionary<string, List<Size>>
            {
                ["same.jp2"] = new() { S(200, 300), S(100, 150) }, // order doesn't matter
                ["sizes.jp2"] = new() { S(100, 151), S(200, 300) },
                ["count.jp2"] = new() { S(100, 150) }
            };

            var check = ThumbnailSizeComparison.Compare("b1234567x", predicted, actual, DateTime.UtcNow);

            check.Source.Should().Be(ThumbnailSizeCheck.SourceLive);
            check.Images.Should().Be(4);
            check.SizesDiffer.Should().Be(1);
            check.CountsDiffer.Should().Be(1);
            check.Unmatched.Should().Be(1);
            check.HasDifferences.Should().BeTrue();
            check.Differences.Should().BeEquivalentTo(new[]
            {
                new ThumbnailSizeDifference
                    { Index = 1, Asset = "sizes.jp2", CountDiffers = false, Expected = "100,150 200,300", Actual = "100,151 200,300" },
                new ThumbnailSizeDifference
                    { Index = 2, Asset = "count.jp2", CountDiffers = true, Expected = "100,150 200,300", Actual = "100,150" }
            });
            check.Problems.Should().ContainSingle().Which.Should().Contain("missing.jp2");
        }

        [Fact]
        public void A_comparison_keeps_the_first_differences_and_counts_them_all()
        {
            var predicted = Enumerable.Range(0, 40)
                .Select(i => ($"{i}.jp2", new List<Size> { S(100, 150) })).ToList();
            var actual = predicted.ToDictionary(p => p.Item1, _ => new List<Size> { S(100, 149) });

            var check = ThumbnailSizeComparison.Compare("b1234567x", predicted, actual, DateTime.UtcNow);

            check.SizesDiffer.Should().Be(40);
            check.Differences.Should().HaveCount(ThumbnailSizeCheck.MaxDifferences);
            check.Differences[0].Asset.Should().Be("0.jp2");
        }

        [Fact]
        public void A_live_comparison_with_no_differences_says_so()
        {
            var predicted = new List<(string, List<Size>)> { ("a.jp2", new List<Size> { S(100, 150) }) };
            var actual = new Dictionary<string, List<Size>> { ["a.jp2"] = new() { S(100, 150) } };

            var check = ThumbnailSizeComparison.Compare("b1234567x", predicted, actual, DateTime.UtcNow);

            check.Images.Should().Be(1);
            check.HasDifferences.Should().BeFalse();
        }

        [Fact]
        public void The_DLCS_sizes_are_read_by_asset_id_from_each_canvas_thumbnail_service()
        {
            var dlcs = DlcsManifest(("b1_0001.jp2", new List<Size> { S(100, 150), S(200, 300) }), ("b1_0002.jp2", null));

            var actual = LiveThumbnailSizeChecker.ActualSizes(dlcs);

            actual.Should().ContainKey("b1_0001.jp2").WhoseValue.Should().HaveCount(2);
            actual.Should().NotContainKey("b1_0002.jp2");
        }

        // ----- Build-time record from the decorator -----

        [Fact]
        public async Task The_build_record_matches_what_the_decorator_found_and_did()
        {
            // the DDS predicted two sizes for each of three images; the DLCS made different sizes for the second
            // and a different number of sizes for the third
            var dds = DdsManifest(
                ("b1_0001.jp2", new List<Size> { S(100, 150), S(200, 300) }),
                ("b1_0002.jp2", new List<Size> { S(100, 150), S(200, 300) }),
                ("b1_0003.jp2", new List<Size> { S(100, 150), S(200, 300) }));
            var dlcs = DlcsManifest(
                ("b1_0001.jp2", new List<Size> { S(100, 150), S(200, 300) }),
                ("b1_0002.jp2", new List<Size> { S(100, 151), S(200, 301) }),
                ("b1_0003.jp2", new List<Size> { S(100, 150) }));

            var results = await Decorator(dlcs).UpdateManifestSizesFromExternal(dds, "b1", new NullLogger<IIIFBuilder>());
            var check = ThumbnailSizeComparison.FromDecoratorResults("b1", results, DateTime.UtcNow);

            check.Source.Should().Be(ThumbnailSizeCheck.SourceBuild);
            check.Images.Should().Be(3);
            check.SizesDiffer.Should().Be(1);
            check.CountsDiffer.Should().Be(1);
            check.Unmatched.Should().Be(0);
            check.Corrected.Should().BeTrue();
            check.Differences.Select(d => (d.Index, d.CountDiffers, d.Expected, d.Actual)).Should().Equal(
                (1, false, "100,150 200,300", "100,151 200,301"),
                (2, true, "100,150 200,300", "100,150"));

            // what the record says about correction is what happened to the Manifest
            ThumbSizes(dds, 1).Should().Be("100,151 200,301");
            ThumbSizes(dds, 2).Should().Be("100,150", "a different number of sizes is corrected too");
            ThumbSizes(dds, 0).Should().Be("100,150 200,300");
        }

        [Fact]
        public async Task An_image_made_before_the_extra_sizes_lists_only_the_thumbnails_the_DLCS_has()
        {
            // b31495588_0001 as built on staging on 17 December 2026: the DDS predicts eight sizes, the DLCS made
            // the four box sizes, and the thumbs service returns 404 for 880 and 1338 wide
            var predicted = new List<Size>
            {
                S(60, 100), S(119, 200), S(239, 400), S(282, 472), S(420, 703), S(611, 1024), S(880, 1473), S(1338, 2240)
            };
            var made = new List<Size> { S(611, 1024), S(239, 400), S(119, 200), S(60, 100) };
            var dds = DdsManifest(("b31495588_0001.jp2", predicted));
            var dlcs = DlcsManifest(("b31495588_0001.jp2", made));

            var results = await Decorator(dlcs).UpdateManifestSizesFromExternal(dds, "b31495588", new NullLogger<IIIFBuilder>());
            var check = ThumbnailSizeComparison.FromDecoratorResults("b31495588", results, DateTime.UtcNow);

            check.CountsDiffer.Should().Be(1);
            check.Corrected.Should().BeTrue();
            ThumbSizes(dds, 0).Should().Be("60,100 119,200 239,400 611,1024");
            var service = (ImageService2)dds.Items![0].Thumbnail![0].Service![0];
            (service.Width, service.Height).Should().Be((611, 1024), "the service's size is its largest thumbnail");
            var thumbnail = (IIIF.Presentation.V3.Content.Image)dds.Items[0].Thumbnail![0];
            thumbnail.Id.Should().EndWith("/full/60,100/0/default.jpg");
        }

        [Fact]
        public async Task The_build_record_says_nothing_was_corrected_when_an_image_cannot_be_matched()
        {
            var dds = DdsManifest(
                ("b1_0001.jp2", new List<Size> { S(100, 150) }),
                ("b1_0002.jp2", new List<Size> { S(100, 150) }));
            var dlcs = DlcsManifest(
                ("b1_0001.jp2", new List<Size> { S(100, 151) }),
                ("other.jp2", new List<Size> { S(100, 150) }));

            var results = await Decorator(dlcs).UpdateManifestSizesFromExternal(dds, "b1", new NullLogger<IIIFBuilder>());
            var check = ThumbnailSizeComparison.FromDecoratorResults("b1", results, DateTime.UtcNow);

            check.Images.Should().Be(2);
            check.SizesDiffer.Should().Be(1);
            check.Unmatched.Should().Be(1);
            check.Corrected.Should().BeFalse();
            check.Problems.Should().ContainSingle().Which.Should().Contain("other.jp2");
            ThumbSizes(dds, 0).Should().Be("100,150", "the decorator leaves the Manifest alone");
        }

        [Fact]
        public async Task The_build_record_counts_no_images_when_the_DLCS_Manifest_cannot_be_loaded()
        {
            var dds = DdsManifest(("b1_0001.jp2", new List<Size> { S(100, 150) }));

            var results = await Decorator(null).UpdateManifestSizesFromExternal(dds, "b1", new NullLogger<IIIFBuilder>());
            var check = ThumbnailSizeComparison.FromDecoratorResults("b1", results, DateTime.UtcNow);

            check.Images.Should().Be(0);
            check.Unmatched.Should().Be(1);
            check.Corrected.Should().BeFalse();
            check.Problems.Should().ContainSingle().Which.Should().StartWith("Unable to retrieve Manifest from DLCS");
        }

        // ----- Store keys -----

        [Theory]
        [InlineData("b21330724_0011")]
        [InlineData("b19974760_233_0024")]
        [InlineData("PP/CRI/J/2/3")]
        [InlineData("odd_id%with spaces")]
        [InlineData("odd%2Fid")]
        public void A_day_key_gives_back_the_check_it_was_made_from(string manifestation)
        {
            var check = new ThumbnailSizeCheck
            {
                Manifestation = manifestation,
                Checked = new DateTime(2026, 12, 17, 15, 5, 18, 123, DateTimeKind.Utc),
                Images = 1480, SizesDiffer = 3, CountsDiffer = 2, Unmatched = 1
            };

            var key = ThumbnailSizeCheckStore.DayKey(check);
            var listing = ThumbnailSizeCheckStore.ParseDayKey(key);

            key.Should().StartWith("_thumb-size-checks/days/2026-12-17/150518123_1480_3_2_1_");
            listing.Should().Be(new ThumbnailSizeCheckListing(check.Checked, manifestation, 1480, 3, 2, 1));
            listing!.Checked.Kind.Should().Be(DateTimeKind.Utc);
        }

        [Theory]
        [InlineData("_thumb-size-checks/latest/b1.json")]
        [InlineData("_thumb-size-checks/days/2026-12-17/notakey.json")]
        [InlineData("_thumb-size-checks/days/2026-12-17/151518123_x_3_2_1_b1.json")]
        [InlineData("_pdf_thumbs/b1.jpg")]
        public void Keys_that_are_not_day_keys_are_ignored(string key)
        {
            ThumbnailSizeCheckStore.ParseDayKey(key).Should().BeNull();
        }

        [Fact]
        public void The_latest_key_keeps_the_identifier_as_a_path()
        {
            ThumbnailSizeCheckStore.LatestKey("PP/CRI/J/2/3").Should().Be("_thumb-size-checks/latest/PP/CRI/J/2/3.json");
        }

        // ----- helpers -----

        private ThumbnailSizeDecorator Decorator(Manifest? dlcsManifest)
        {
            var handler = new StubHandler(dlcsManifest?.AsJson());
            return new ThumbnailSizeDecorator(new ExternalIIIFReader(
                new NullLogger<ExternalIIIFReader>(), new HttpClient(handler), dlcsOptions));
        }

        private static string ThumbSizes(Manifest manifest, int canvas) =>
            ThumbnailSizeComparison.Format(
                ((ImageService2)manifest.Items![canvas].Thumbnail![0].Service![0]).Sizes);

        private static Manifest DdsManifest(params (string Asset, List<Size> Sizes)[] images) =>
            new()
            {
                Id = Host + "/presentation/b1",
                Items = images.Select((image, i) =>
                {
                    var largest = image.Sizes.Last();
                    var thumbService = new ImageService2
                    {
                        Id = $"{Host}/thumbs/{image.Asset}",
                        Sizes = image.Sizes.ToList(),
                        Width = largest.Width,
                        Height = largest.Height
                    };
                    return new Canvas
                    {
                        Id = $"{Host}/presentation/b1/canvases/{i}",
                        Thumbnail = new List<ExternalResource>
                        {
                            new Image { Id = $"{thumbService.Id}/full/100,150/0/default.jpg", Service = new List<IService> { thumbService } }
                        },
                        Items = new List<AnnotationPage>
                        {
                            new()
                            {
                                Items = new List<IAnnotation>
                                {
                                    new PaintingAnnotation { Body = new Image { Id = $"{Host}/image/{image.Asset}/full/max/0/default.jpg" } }
                                }
                            }
                        }
                    };
                }).ToList()
            };

        private static Manifest DlcsManifest(params (string Asset, List<Size>? Sizes)[] images) =>
            new()
            {
                Id = "https://dlcs.test/iiif-resource/b1",
                Items = images.Select((image, i) => new Canvas
                {
                    Id = $"https://dlcs.test/canvas/{i}",
                    Thumbnail = image.Sizes == null
                        ? null
                        : new List<ExternalResource>
                        {
                            new Image
                            {
                                Id = $"https://dlcs.test/thumbs/5/{image.Asset}/full/100,150/0/default.jpg",
                                Service = new List<IService>
                                {
                                    new ImageService2 { Id = $"https://dlcs.test/thumbs/5/{image.Asset}", Sizes = image.Sizes }
                                }
                            }
                        }
                }).ToList()
            };

        private IIIFBuilder MakeBuilder(IMetsRepository metsRepository, IIdentityService identityService)
        {
            var dds = A.Fake<IDds>();
            A.CallTo(() => dds.GetManifestationMetadata(A<DdsIdentity>._))
                .ReturnsLazily((DdsIdentity id) =>
                    new ManifestationMetadata(id, new List<Manifestation>(), new List<Metadata>()));
            A.CallTo(() => dds.GetManifestationsForChildren(A<string>._)).Returns(new List<Manifestation>());
            return new IIIFBuilder(
                dds,
                metsRepository,
                A.Fake<IDigitalObjectRepository>(),
                A.Fake<ICatalogue>(),
                ddsOptions,
                dlcsOptions,
                new UriPatterns(ddsOptions),
                new NullLogger<IIIFBuilder>(),
                new ThumbnailSizeDecorator(new ExternalIIIFReader(
                    new NullLogger<ExternalIIIFReader>(), new HttpClient(), dlcsOptions)),
                identityService);
        }

        private static Work WorkFor(string package) => new()
        {
            Id = "a2239muq",
            Title = "A work catalogued in Sierra",
            WorkType = new LabelledEntity { Id = "a", Label = "Books" },
            Identifiers = new[]
            {
                new Identifier { IdentifierType = new LabelledEntity { Id = "sierra-system-number" }, Value = package }
            }
        };

        private class StubHandler : HttpMessageHandler
        {
            private readonly string? json;

            public StubHandler(string? json) => this.json = json;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(json == null
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
