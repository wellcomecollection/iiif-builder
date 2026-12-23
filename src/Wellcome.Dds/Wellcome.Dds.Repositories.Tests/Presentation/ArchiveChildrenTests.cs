using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Strings;
using Microsoft.Extensions.Options;
using Wellcome.Dds.AssetDomain.DigitalObjects;
using Wellcome.Dds.AssetDomain.Dlcs;
using Wellcome.Dds.AssetDomainRepositories.DigitalObjects;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Presentation;
using Xunit;

namespace Wellcome.Dds.Repositories.Tests.Presentation
{
    public class ArchiveChildrenTests
    {
        private const string Archives = "https://test/presentation/collections/archives/";

        private readonly IIIFBuilderParts sut = new(
            A.Fake<IDigitalObjectRepository>(),
            new UriPatterns(Options.Create(new DdsOptions
            {
                LinkedDataDomain = "https://test",
                WellcomeCollectionApi = "https://test.api",
                ApiWorkTemplate = "https://test.api/works"
            })),
            "https://dlcs",
            false,
            Array.Empty<string>(),
            new DlcsImageAccess(DlcsSizeModel.Explicit, 1000, false));

        private static Manifestation Row(string id, string reference) =>
            new()
            {
                Id = id,
                ReferenceNumber = reference,
                FirstFileThumbnail = $"https://thumbs/{id}",
                FirstFileThumbnailDimensions = "[[1000,1000],[100,100]]"
            };

        private Collection BuildCollection(params Manifestation[] known)
        {
            var collection = new Collection { Label = new LanguageMap("en", "Thesis") };
            var parts = new[] { "PENROSE/2/1/3", "PENROSE/2/1/4", "PENROSE/2/1/5" }
                .Select(reference => new Work { ReferenceNumber = reference, Title = reference })
                .ToArray();
            sut.ArchiveCollectionStructure(collection,
                new Work { ReferenceNumber = "PENROSE/2/1", Title = "Thesis", Parts = parts },
                () => known.ToList());
            return collection;
        }

        [Fact]
        public void Children_With_A_Manifestation_Are_Listed_As_Manifests()
        {
            var collection = BuildCollection(Row("b1", "PENROSE/2/1/3"), Row("b2", "PENROSE/2/1/4"));

            collection.Items.Should().AllBeOfType<Manifest>();
            Ids(collection).Should().Equal(Archives + "PENROSE/2/1/3", Archives + "PENROSE/2/1/4");
        }

        [Fact]
        public void A_Child_With_Several_Manifestations_Is_Listed_Once()
        {
            // The work has been digitised twice, or its one b number has several volumes
            var collection = BuildCollection(
                Row("b33918119", "PENROSE/2/1/3"),
                Row("b20216439", "PENROSE/2/1/3"),
                Row("b20216440", "PENROSE/2/1/4"));

            Ids(collection).Should().Equal(Archives + "PENROSE/2/1/3", Archives + "PENROSE/2/1/4");
        }

        [Fact]
        public void The_Manifestation_Chosen_Does_Not_Depend_On_The_Order_From_The_Database()
        {
            var first = Row("b20216439", "PENROSE/2/1/3");
            var second = Row("b33918119", "PENROSE/2/1/3");

            foreach (var collection in new[] { BuildCollection(first, second), BuildCollection(second, first) })
            {
                collection.Items.Should().ContainSingle()
                    .Which.Should().BeOfType<Manifest>()
                    .Which.Thumbnail.Should().ContainSingle()
                    .Which.Id.Should().StartWith("https://thumbs/b20216439");
            }
        }

        private static List<string> Ids(Collection collection) =>
            collection.Items.Cast<ResourceBase>().Select(item => item.Id).ToList();
    }
}
