using System;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories;
using Wellcome.Dds.Server.Controllers;
using Xunit;

#nullable enable

namespace Wellcome.Dds.Server.Tests.Controllers
{
    /// <summary>
    /// The archives routes, and the presentation path's fallback when nothing is stored, redirect a work
    /// with a IIIF digital location to its Manifest. The b-number they redirect to must be the digitised one.
    /// A born digital item is redirected to the Manifest under its archive reference, as the DDS holds it,
    /// and not to the b-number of its Sierra record, where there is nothing.
    /// </summary>
    public class PresentationControllerArchivesFallbackTests
    {
        private const string Root = "https://test.linkeddata/presentation";

        private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
        private readonly DdsContext ddsContext = new(new DbContextOptionsBuilder<DdsContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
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
                ddsContext,
                A.Fake<IIIIFBuilder>(),
                catalogue,
                null,
                identityService)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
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

            var result = await sut.ArchivesReference("b30413552", fromPresentationPath: true);

            result.Should().BeOfType<NotFoundResult>();
        }

        [Fact]
        public async Task The_print_record_redirects_to_the_digitised_b_number()
        {
            GivenAMergedPrintAndERecord("b12705251");

            var result = await sut.ArchivesReference("b12705251", fromPresentationPath: true);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/b30413552");
        }

        [Fact]
        public async Task The_IIIF_2_route_redirects_to_the_digitised_b_number()
        {
            GivenAMergedPrintAndERecord("b12705251");

            var result = await sut.ArchivesReferenceV2("b12705251");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/b30413552");
        }

        [Fact]
        public async Task A_location_that_names_no_b_number_falls_back_to_the_Sierra_b_number()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PPCRI/A/1")).Returns(WorkWith(
                "https://iiif.wellcomecollection.org/presentation/PPCRI_A_1", "b16784613"));

            var result = await sut.ArchivesReference("PPCRI/A/1", fromPresentationPath: true);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/b16784613");
        }

        // sjr92kt4: a born digital item. Its work has a Sierra record too, and the DDS has built its Manifest.
        private const string BornDigitalWorkId = "sjr92kt4";

        private void GivenABornDigitalItem(string requested, string? iiifLocation, string storedAs = "PPJLE/A/5/3")
        {
            var work = iiifLocation == null
                ? new Work { Id = BornDigitalWorkId, ReferenceNumber = "PP/JLE/A/5/3" }
                : WorkWith(iiifLocation, "b33743000");
            work.Id = BornDigitalWorkId;
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier(requested)).Returns(work);
            ddsContext.Manifestations.Add(new Manifestation
            {
                Id = storedAs,
                PackageIdentifier = storedAs,
                ManifestationIdentifier = storedAs,
                WorkId = BornDigitalWorkId,
                CalmRef = storedAs
            });
            ddsContext.SaveChanges();
        }

        [Theory]
        [InlineData("ppjle/a/5/3")]
        [InlineData("PPJLE/a/5/3")]
        [InlineData("PP/JLE/A/5/3")]
        public async Task A_born_digital_item_asked_for_in_another_form_redirects_to_its_Manifest(string requested)
        {
            GivenABornDigitalItem(requested, "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReference(requested, fromPresentationPath: true);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Fact]
        public async Task A_born_digital_item_the_catalogue_gives_no_location_for_still_redirects_to_its_Manifest()
        {
            GivenABornDigitalItem("ppjle/a/5/3", iiifLocation: null);

            var result = await sut.ArchivesReference("ppjle/a/5/3", fromPresentationPath: true);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Fact]
        public async Task The_archives_route_redirects_a_born_digital_item_to_its_Manifest()
        {
            GivenABornDigitalItem("PPJLE/A/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReference("PPJLE/A/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/PPJLE/A/5/3");
        }

        [Fact]
        public async Task The_IIIF_2_route_redirects_a_born_digital_item_to_its_Manifest()
        {
            GivenABornDigitalItem("ppjle/a/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReferenceV2("ppjle/a/5/3");

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/v2/PPJLE/A/5/3");
        }

        [Fact]
        public async Task A_born_digital_Manifest_that_is_not_in_storage_is_404_and_not_a_redirect_to_itself()
        {
            // The presentation path only falls back to here when the Manifest asked for is not in storage
            GivenABornDigitalItem("PPJLE/A/5/3", "https://iiif.wellcomecollection.org/presentation/PPJLE/A/5/3");

            var result = await sut.ArchivesReference("PPJLE/A/5/3", fromPresentationPath: true);

            result.Should().BeOfType<NotFoundResult>();
        }

        [Fact]
        public async Task A_digitised_item_with_a_stored_Manifest_still_takes_its_b_number_from_the_work()
        {
            // A work with many volumes has many rows; the work says which b-number is the whole thing
            GivenAMergedPrintAndERecord("b12705251");
            ddsContext.Manifestations.Add(new Manifestation
            {
                Id = "b30413552_0002",
                PackageIdentifier = "b30413552",
                ManifestationIdentifier = "b30413552_0002",
                WorkId = "nadgt6ed"
            });
            ddsContext.SaveChanges();

            var result = await sut.ArchivesReference("b12705251", fromPresentationPath: true);

            result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be($"{Root}/b30413552");
        }

        [Fact]
        public async Task The_IIIF_2_route_is_404_when_the_work_has_no_b_number()
        {
            A.CallTo(() => catalogue.GetWorkByOtherIdentifier("PPCRI/A/1")).Returns(WorkWith(
                "https://iiif.wellcomecollection.org/presentation/PPCRI_A_1"));

            var result = await sut.ArchivesReferenceV2("PPCRI/A/1");

            result.Should().BeOfType<NotFoundResult>();
        }
    }
}
