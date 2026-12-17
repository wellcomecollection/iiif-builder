using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Utils.Storage;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories;
using Wellcome.Dds.Server.Controllers;
using Xunit;

namespace Wellcome.Dds.Server.Tests.Controllers
{
    /// <summary>
    /// The canonical presentation path and the explicit /v2/ and /v3/ paths behave the same way when nothing is
    /// stored for the identifier requested: one that names a Manifest or Collection another way, such as a work id,
    /// redirects to it, on the path it came in on. Uses the DDS's own records (manifestations) first, then the
    /// catalogue.
    /// </summary>
    public class PresentationControllerWorkIdRedirectTests : IDisposable
    {
        private const string Root = "https://test.linkeddata/presentation";

        private readonly HashSet<string> stored = new();
        private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
        private readonly DdsContext ddsContext;
        private readonly IStorage storage = A.Fake<IStorage>();
        private readonly IIdentityService identityService = A.Fake<IIdentityService>();
        private readonly PresentationController sut;

        public PresentationControllerWorkIdRedirectTests()
        {
            A.CallTo(() => storage.GetStream("presentation", A<string>._))
                .ReturnsLazily((string _, string path) => Task.FromResult<Stream?>(
                    stored.Contains(path) ? new MemoryStream(Encoding.UTF8.GetBytes("{}")) : null));
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(A<string>._)).Returns(Task.FromResult<Work?>(null));
            A.CallTo(() => identityService.GetIdentity(A<string>._))
                .ReturnsLazily((string s) => ParsingIdentityService.Parse(s));
            ddsContext = new DdsContext(new DbContextOptionsBuilder<DdsContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            sut = Controller();
        }

        private PresentationController Controller(string? rewriteDomainLinksTo = null)
        {
            var options = Options.Create(new DdsOptions
            {
                LinkedDataDomain = "https://test.linkeddata",
                RewriteDomainLinksTo = rewriteDomainLinksTo,
                PresentationContainer = "presentation",
                WellcomeCollectionApi = "https://test.wellcomeapi",
                ApiWorkTemplate = "https://api.wellcomecollection.org/catalogue/v2/works"
            });
            var linkRewriter = new LinkRewriter(options);
            return new PresentationController(
                new NullLogger<PresentationController>(),
                options,
                new Helpers(storage, linkRewriter),
                new UriPatterns(options),
                ddsContext,
                A.Fake<IIIIFBuilder>(),
                catalogue,
                linkRewriter,
                identityService)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        public void Dispose() => ddsContext.Dispose();

        private void Stored(string identifier)
        {
            stored.Add($"v2/{identifier}");
            stored.Add($"v3/{identifier}");
        }

        private void Manifestation(string identifier, string package, string workId)
        {
            ddsContext.Manifestations.Add(new Manifestation
            {
                Id = identifier, ManifestationIdentifier = identifier, PackageIdentifier = package, WorkId = workId
            });
            ddsContext.SaveChanges();
        }

        // Real pairs from production: gpd6ycuy is b30777537, three volumes; rfbderua is b30074976, a single volume.
        private void GivenAMultiVolumeWorkAndASingleVolumeOne()
        {
            Stored("b30777537");
            foreach (var volume in new[] { "b30777537_0001", "b30777537_0002", "b30777537_0003" })
            {
                Stored(volume);
                Manifestation(volume, "b30777537", "gpd6ycuy");
            }
            Stored("b30074976");
            Manifestation("b30074976", "b30074976", "rfbderua");
        }

        public static IEnumerable<object[]> Paths =>
            new[] { new object[] { "" }, new object[] { "v2/" }, new object[] { "v3/" } };

        private Task<IActionResult> Get(string path, string id) => path switch
        {
            "v2/" => sut.V2(id),
            "v3/" => sut.V3(id),
            _ => sut.Index(id)
        };

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_work_id_redirects_to_its_Manifest_on_every_path(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();

            var result = await Get(path, "rfbderua");

            result.Should().BeOfType<RedirectResult>().Which.Should().BeEquivalentTo(
                new { Url = $"{Root}/{path}b30074976", Permanent = true });
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_multi_volume_work_id_redirects_to_its_Collection_not_a_volume(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();

            var result = await Get(path, "gpd6ycuy");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}b30777537");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task What_is_stored_is_served(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();

            (await Get(path, "b30074976")).Should().BeOfType<FileStreamResult>();
            (await Get(path, "b30777537_0002")).Should().BeOfType<FileStreamResult>();
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_known_Manifestation_with_nothing_stored_is_404_and_no_redirect_to_itself(string path)
        {
            Manifestation("b30074976", "b30074976", "rfbderua");

            var result = await Get(path, "b30074976");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_b_number_in_another_form_redirects_to_the_stored_form_on_the_same_path(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();

            var result = await Get(path, "B30074976");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}b30074976");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task An_identifier_nobody_knows_is_404(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();

            var result = await Get(path, "zzzzzzzz");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_born_digital_item_in_the_wrong_case_redirects_through_the_catalogue_on_the_same_path(string path)
        {
            Stored("PPJLE/A/5/3");
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("ppjle/a/5/3")).Returns(new Work
            {
                Id = "sjr92kt4",
                Items = new[]
                {
                    new Item
                    {
                        Locations = new[]
                        {
                            new Location
                            {
                                LocationType = new LabelledEntity { Id = "iiif-presentation" },
                                Url = "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3"
                            }
                        }
                    }
                }
            });

            var result = await Get(path, "ppjle/a/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Should().BeEquivalentTo(
                new { Url = $"{Root}/{path}PPJLE/A/5/3", Permanent = false }, "the catalogue's answer can change");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task An_archive_node_without_a_Manifest_redirects_to_its_archive_Collection_on_the_same_path(string path)
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PPCRI/A")).Returns(new Work
            {
                Id = "a2b3c4d5", ReferenceNumber = "PPCRI/A"
            });

            var result = await Get(path, "PPCRI/A");

            result.Should().BeOfType<RedirectResult>().Which.Should().BeEquivalentTo(
                new { Url = $"{Root}/{path}collections/archives/PPCRI/A", Permanent = false });
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_work_with_neither_a_IIIF_location_nor_a_reference_number_is_404(string path)
        {
            // a2289waz: a zine in closed stores, never digitised. Production redirected it to the archives root.
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("a2289waz")).Returns(new Work { Id = "a2289waz" });

            var result = await Get(path, "a2289waz");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_catalogue_that_does_not_answer_gives_404_not_500(string path)
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("ppjle/a/5/3"))
                .ThrowsAsync(new HttpRequestException("503 Service Unavailable"));

            var result = await Get(path, "ppjle/a/5/3");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_location_naming_an_invalid_b_number_is_404_not_500(string path)
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("ppjle/a/5/3")).Returns(new Work
            {
                Id = "sjr92kt4",
                Items = new[]
                {
                    new Item
                    {
                        Locations = new[]
                        {
                            new Location
                            {
                                LocationType = new LabelledEntity { Id = "iiif-presentation" },
                                Url = "https://iiif.wellcomecollection.org/presentation/b12345678" // wrong check digit
                            }
                        }
                    }
                }
            });

            var result = await Get(path, "ppjle/a/5/3");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_CALM_reference_redirects_to_the_Manifestation_that_carries_it(string path)
        {
            // SB/1/1/298 was catalogued in CALM and digitised through Goobi as b19995271
            Stored("b19995271");
            ddsContext.Manifestations.Add(new Manifestation
            {
                Id = "b19995271", ManifestationIdentifier = "b19995271", PackageIdentifier = "b19995271",
                WorkId = "w3n9x2ab", CalmRef = "SB/1/1/298"
            });
            await ddsContext.SaveChangesAsync();

            var result = await Get(path, "SB/1/1/298");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}b19995271");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_reference_carried_by_one_volume_redirects_to_that_volume_not_the_Collection(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();
            var volume = await ddsContext.Manifestations.FindAsync("b30777537_0002");
            volume!.CalmAltRef = "XYZ/2";
            await ddsContext.SaveChangesAsync();

            var result = await Get(path, "XYZ/2");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}b30777537_0002");
        }

        [Theory]
        [InlineData("v2/", "http://iiif.io/api/presentation/3/context.json")]
        [InlineData("v3/", "http://iiif.io/api/presentation/2/context.json")]
        public async Task A_version_path_serves_its_own_version_whatever_the_Accept_header_says(string path, string otherContext)
        {
            Stored("b30074976");
            sut.ControllerContext.HttpContext.Request.Headers.Accept = $"application/ld+json;profile=\"{otherContext}\"";

            var result = await Get(path, "b30074976");

            result.Should().BeOfType<FileStreamResult>().Which.ContentType.Should()
                .Contain(path == "v2/" ? "presentation/2" : "presentation/3");
        }

        [Fact]
        public async Task The_casing_redirect_rewrites_the_domain_for_local_development()
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();
            var local = Controller("http://localhost:8084");

            var result = await local.V2("B30074976");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should()
                .Be("http://localhost:8084/presentation/v2/b30074976");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task Canvas_and_range_ids_are_404_without_reading_storage(string path)
        {
            // Never minted on the version paths, and never served on their own on any path
            stored.Add($"{(path == "" ? "v3/" : path)}b30074976/canvases/b30074976_0001.jp2");

            var canvas = await Get(path, "b30074976/canvases/b30074976_0001.jp2");
            var range = await Get(path, "b30074976/ranges/r-1");

            canvas.Should().BeOfType<NotFoundObjectResult>();
            range.Should().BeOfType<NotFoundObjectResult>();
            A.CallTo(() => storage.GetStream(A<string>._, A<string>._)).MustNotHaveHappened();
            sut.Response.Headers.CacheControl.ToString().Should().StartWith("public, s-maxage=2592000");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_redirect_escapes_characters_a_Location_header_cannot_carry(string path)
        {
            // These were 500s: Kestrel refuses a header with non-ASCII or control characters
            var accented = await Get(path, "a_\u00e9");
            var injected = await Get(path, "a_b\r\nX-Injected: 1");
            var percent = await Get(path, "a_100%"); // or the next request would decode it again

            accented.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}a/%C3%A9");
            injected.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}a/b%0D%0AX-Injected:%201");
            percent.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}a/100%25");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task Only_the_path_s_own_presentation_segment_takes_the_version(string path)
        {
            var result = await Get(path, "x_presentation_y");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/{path}x/presentation/y");
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public async Task A_records_lookup_that_fails_gives_404_not_500(string path)
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();
            ddsContext.Dispose(); // any query now throws ObjectDisposedException

            var result = await Get(path, "gpd6ycuy");

            result.Should().BeOfType<NotFoundResult>();
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(A<string>._)).MustNotHaveHappened();
        }

        [Theory]
        [InlineData("b30074976")]
        [InlineData("b2914615x")]
        [InlineData("b19974760_233_0024")]
        [InlineData("b30777537_0002")]
        [InlineData("PPJLE/A/5/3")]
        [InlineData("PP/SUL/B/1/7/16")]
        [InlineData("SAPHY/Z/3/5/21a/2/71")]
        [InlineData("(no-collection)")]
        public void Every_identifier_published_today_is_left_as_it_is(string identifier)
        {
            PresentationController.PathEscaped(identifier).Should().Be(identifier);
        }

        [Fact]
        public async Task The_canonical_path_redirects_to_the_canonical_path_whatever_version_is_asked_for()
        {
            GivenAMultiVolumeWorkAndASingleVolumeOne();
            sut.ControllerContext.HttpContext.Request.Headers.Accept =
                "application/ld+json;profile=\"http://iiif.io/api/presentation/2/context.json\"";

            var result = await sut.Index("rfbderua");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/b30074976");
        }

        [Fact]
        public async Task The_canonical_path_serves_the_version_asked_for()
        {
            stored.Add("v2/b30074976");
            sut.ControllerContext.HttpContext.Request.Headers.Accept =
                "application/ld+json;profile=\"http://iiif.io/api/presentation/2/context.json\"";

            var result = await sut.Index("b30074976");

            result.Should().BeOfType<FileStreamResult>().Which.ContentType.Should().Contain("presentation/2");
        }

        [Fact]
        public async Task A_version_path_serves_what_is_stored_under_exactly_that_name_without_asking_who_it_is()
        {
            // Not a valid identifier as the identity service reads it, but stored, so served as before
            stored.Add("v2/not a valid identifier");

            var result = await sut.V2("not a valid identifier");

            result.Should().BeOfType<FileStreamResult>();
        }
    }

    public class ManifestationRedirectTests
    {
        private static ManifestationKey Key(string manifestation, string package) => new(manifestation, package);

        [Fact]
        public void Nothing_known_gives_nothing() =>
            ManifestationRedirect.TargetFor("gpd6ycuy", Array.Empty<ManifestationKey>()).Should().BeNull();

        [Fact]
        public void One_Manifestation_gives_its_Manifest() =>
            ManifestationRedirect.TargetFor("rfbderua", new[] { Key("b30074976", "b30074976") })
                .Should().Be("b30074976");

        [Fact]
        public void The_volumes_of_one_package_give_its_Collection() =>
            ManifestationRedirect.TargetFor("gpd6ycuy", new[]
            {
                Key("b30777537_0002", "b30777537"), Key("b30777537_0001", "b30777537"), Key("b30777537_0003", "b30777537")
            }).Should().Be("b30777537");

        [Fact]
        public void A_born_digital_item_gives_its_Manifest() =>
            ManifestationRedirect.TargetFor("sjr92kt4", new[] { Key("PPJLE/A/5/3", "PPJLE/A/5/3") })
                .Should().Be("PPJLE/A/5/3");

        [Fact]
        public void Several_packages_give_nothing() =>
            ManifestationRedirect.TargetFor("nadgt6ed", new[] { Key("b12705251", "b12705251"), Key("b30413552", "b30413552") })
                .Should().BeNull();

        [Fact]
        public void The_identifier_itself_gives_itself() =>
            ManifestationRedirect.TargetFor("b30777537_0001", new[] { Key("b30777537_0001", "b30777537") })
                .Should().Be("b30777537_0001");

        [Fact]
        public void The_identifier_itself_gives_itself_even_when_other_volumes_match_too() =>
            // A volume with nothing stored is not found; it does not become its work's Collection
            ManifestationRedirect.TargetFor("b30777537_0001", new[]
            {
                Key("b30777537_0002", "b30777537"), Key("b30777537_0001", "b30777537")
            }).Should().Be("b30777537_0001");
    }
}
