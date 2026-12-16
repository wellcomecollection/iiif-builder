using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Server.Controllers;
using Xunit;
using Version = IIIF.Presentation.Version;

#nullable enable

namespace Wellcome.Dds.Server.Tests.Controllers
{
    /// <summary>
    /// The archives routes, and the presentation path's fallback when nothing is stored, redirect a work
    /// with a IIIF digital location to its Manifest. The b-number they redirect to must be the digitised one.
    /// A born digital item is redirected to the Manifest its digital location names, under its archive
    /// reference, and not to the b-number of its Sierra record, where there is nothing.
    /// </summary>
    public class PresentationControllerArchivesFallbackTests
    {
        private const string Root = "https://test.linkeddata/presentation";

        private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
        private readonly PresentationController sut;

        public PresentationControllerArchivesFallbackTests()
        {
            var identityService = A.Fake<IIdentityService>();
            A.CallTo(() => identityService.GetIdentity(A<string>._))
                .ReturnsLazily((string s) => ParsingIdentityService.Parse(s));
            var options = Options.Create(new DdsOptions
            {
                LinkedDataDomain = "https://test.linkeddata",
                WellcomeCollectionApi = "https://test.wellcomeapi",
                ApiWorkTemplate = "https://api.wellcomecollection.org/catalogue/v2/works"
            });
            sut = new PresentationController(
                new NullLogger<PresentationController>(),
                options,
                null,
                new UriPatterns(options),
                null,
                A.Fake<IIIIFBuilder>(),
                catalogue,
                null,
                identityService)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        // What a presentation path falls back to when nothing is stored for the request
        private Task<IActionResult> FromPresentationPath(string requested, Version? pathVersion = null) =>
            sut.RedirectFromCatalogue(ParsingIdentityService.Parse(requested), pathVersion);

        private static Work WorkWithLocations(params string[] iiifLocations)
        {
            var work = WorkWith(iiifLocations[0], "b33743000");
            var items = new Item[iiifLocations.Length];
            for (var i = 0; i < iiifLocations.Length; i++)
            {
                items[i] = new Item
                {
                    Locations = new[]
                    {
                        new Location
                        {
                            LocationType = new LabelledEntity { Id = "iiif-presentation" },
                            Url = iiifLocations[i]
                        }
                    }
                };
            }
            work.Items = items;
            return work;
        }

        private static Work WorkWith(string iiifLocation, params string[] sierraBNumbers)
        {
            var identifiers = new Identifier[sierraBNumbers.Length];
            for (var i = 0; i < sierraBNumbers.Length; i++)
            {
                identifiers[i] = new Identifier
                {
                    IdentifierType = new LabelledEntity { Id = "sierra-system-number" },
                    Value = sierraBNumbers[i]
                };
            }
            return new Work
            {
                Id = "nadgt6ed",
                Identifiers = identifiers,
                Items = new[]
                {
                    new Item
                    {
                        Locations = new[]
                        {
                            new Location
                            {
                                LocationType = new LabelledEntity { Id = "iiif-presentation" },
                                Url = iiifLocation
                            }
                        }
                    }
                }
            };
        }

        // nadgt6ed: merged from the print record b12705251 and the e-record b30413552, print listed first
        private void GivenAMergedPrintAndERecord(string requested) =>
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(requested)).Returns(WorkWith(
                "https://iiif.wellcomecollection.org/presentation/v2/b30413552", "b12705251", "b30413552"));

        [Fact]
        public async Task The_digitised_b_number_is_not_redirected_to_the_print_record()
        {
            GivenAMergedPrintAndERecord("b30413552");

            var result = await FromPresentationPath("b30413552");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Fact]
        public async Task The_print_record_redirects_to_the_digitised_b_number()
        {
            GivenAMergedPrintAndERecord("b12705251");

            var result = await FromPresentationPath("b12705251");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/b30413552");
        }

        [Fact]
        public async Task The_IIIF_2_route_redirects_to_the_digitised_b_number()
        {
            GivenAMergedPrintAndERecord("b12705251");

            var result = await sut.ArchivesReferenceV2("b12705251");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/b30413552");
        }

        // sjr92kt4: a born digital item. Its work has a Sierra record too, but the Manifest is under the reference.
        private void GivenABornDigitalItem(string requested, string iiifLocation) =>
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(requested)).Returns(WorkWith(iiifLocation, "b33743000"));

        [Theory]
        [InlineData("ppjle/a/5/3")]  // wrong case: the catalogue finds the work all the same
        [InlineData("PPJLE/a/5/3")]
        [InlineData("PP/JLE/A/5/3")] // the catalogue's form of the reference
        public async Task A_born_digital_item_asked_for_in_another_form_redirects_to_the_Manifest_its_location_names(
            string requested)
        {
            GivenABornDigitalItem(requested, "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await FromPresentationPath(requested);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Theory]
        [InlineData("https://iiif.wellcomecollection.org/presentation/PPJLE_A_5_3")]
        [InlineData("https://iiif.wellcomecollection.org/presentation/v2/PPJLE/A/5/3")]
        [InlineData("https://iiif.wellcomecollection.org/presentation/PPJLE%2FA%2F5%2F3")]
        [InlineData("https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3/")]
        [InlineData("https://iiif.wellcomecollection.org/iiif/PPJLE/A/5/3/manifest")]
        public async Task A_born_digital_location_in_any_of_its_forms_gives_the_Manifest_with_slashes(string iiifLocation)
        {
            GivenABornDigitalItem("ppjle/a/5/3", iiifLocation);

            var result = await FromPresentationPath("ppjle/a/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Fact]
        public async Task A_born_digital_item_is_not_redirected_to_the_b_number_of_its_Sierra_record()
        {
            GivenABornDigitalItem("ppjle/a/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await FromPresentationPath("ppjle/a/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().NotContain("b33743000");
        }

        [Fact]
        public async Task A_born_digital_Manifest_asked_for_as_it_is_named_is_404_and_not_a_redirect_to_itself()
        {
            // The presentation path only falls back to here when there is nothing in storage for the request
            GivenABornDigitalItem("PPJLE/A/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await FromPresentationPath("PPJLE/A/5/3");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Theory]
        [InlineData("PPJLE/A/5/3")]
        [InlineData("ppjle/a/5/3")]
        [InlineData("PP/JLE/A/5/3")]
        public async Task The_archives_route_redirects_any_form_to_the_Manifest_even_the_Manifests_own_identifier(string requested)
        {
            // The archives path and the Manifest's path differ, so redirecting cannot loop
            GivenABornDigitalItem(requested, "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReference(requested);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Fact]
        public async Task The_IIIF_2_route_redirects_a_born_digital_item_to_the_Manifest_its_location_names()
        {
            GivenABornDigitalItem("PP/JLE/A/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReferenceV2("PP/JLE/A/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/PPJLE/A/5/3");
        }

        [Fact]
        public async Task The_IIIF_2_route_gives_the_Manifest_with_slashes_for_a_location_with_underscores()
        {
            GivenABornDigitalItem("ppjle/a/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE_A_5_3");

            var result = await sut.ArchivesReferenceV2("ppjle/a/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/PPJLE/A/5/3");
        }

        [Theory]
        [InlineData("ppjle/a/5/4")]
        [InlineData("PP/JLE/A/5/4")]
        [InlineData("PPJLE/a/5/4")]
        public async Task A_work_with_several_locations_redirects_to_the_one_asked_for(string requested)
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(requested)).Returns(WorkWithLocations(
                "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3",
                "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/4"));

            var v3 = await FromPresentationPath(requested);
            var v2 = await sut.ArchivesReferenceV2(requested);

            v3.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/4");
            v2.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/PPJLE/A/5/4");
        }

        // Both references are real; without separators they are the same letters and digits
        [Theory]
        [InlineData("PPDBL/B/14", "PPDBL/B/14")]
        [InlineData("ppdbl/b/14", "PPDBL/B/14")]
        [InlineData("PPDBL_B_14", "PPDBL/B/14")]
        [InlineData("PPDBL/B/1/4", "PPDBL/B/1/4")]
        [InlineData("ppdbl/b/1/4", "PPDBL/B/1/4")]
        public async Task References_that_differ_only_in_separators_are_told_apart(string requested, string expected)
        {
            foreach (var locations in new[]
                     {
                         new[] { "PPDBL/B/1/4", "PPDBL/B/14" },
                         new[] { "PPDBL/B/14", "PPDBL/B/1/4" }
                     })
            {
                A.CallTo(() => catalogue.GetWorkByOtherIdentifier(requested)).Returns(WorkWithLocations(
                    $"https://iiif.wellcomecollection.org/presentation/{locations[0]}",
                    $"https://iiif.wellcomecollection.org/presentation/{locations[1]}"));

                var result = await sut.ArchivesReferenceV2(requested);

                result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/{expected}");
            }
        }

        [Fact]
        public async Task A_work_with_several_locations_none_of_them_asked_for_redirects_to_the_first()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PP/JLE/A/5")).Returns(WorkWithLocations(
                "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3",
                "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/4"));

            var result = await FromPresentationPath("PP/JLE/A/5");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Fact]
        public async Task A_location_that_names_nothing_falls_back_to_the_Sierra_b_number()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PPCRI/A/1")).Returns(WorkWith(
                "https://example.org/somewhere/else", "b16784613"));

            var result = await FromPresentationPath("PPCRI/A/1");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/b16784613");
        }

        [Fact]
        public async Task The_IIIF_3_route_is_404_when_the_location_names_nothing_and_the_work_has_no_b_number()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PPCRI/A/1")).Returns(WorkWith(
                "https://example.org/somewhere/else"));

            var result = await FromPresentationPath("PPCRI/A/1");

            result.Should().BeOfType<NotFoundResult>();
        }

        [Fact]
        public async Task The_IIIF_2_route_redirects_a_request_for_the_Manifests_own_identifier_to_the_Manifest()
        {
            // Unlike the IIIF 3 route, the target is a different path (presentation/v2/...), so this is no loop
            GivenABornDigitalItem("PPJLE/A/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReferenceV2("PPJLE/A/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/PPJLE/A/5/3");
        }

        [Fact]
        public async Task The_IIIF_2_route_is_404_when_the_location_names_nothing_and_the_work_has_no_b_number()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PPCRI/A/1")).Returns(WorkWith(
                "https://example.org/somewhere/else"));

            var result = await sut.ArchivesReferenceV2("PPCRI/A/1");

            result.Should().BeOfType<NotFoundResult>();
        }
    }
}
