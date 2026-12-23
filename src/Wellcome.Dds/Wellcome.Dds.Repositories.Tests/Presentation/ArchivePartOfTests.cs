using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using IIIF.Presentation.V3;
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
    public class ArchivePartOfTests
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

        private static Work Level(string reference, string title, int totalParts = 3) =>
            new() { Id = title.ToLowerInvariant(), ReferenceNumber = reference, Title = title, TotalParts = totalParts };

        private List<string> BuildChain(params Work[] partOf)
        {
            var manifest = new Manifest();
            sut.ArchiveCollectionStructure(manifest,
                new Work { ReferenceNumber = "GALTON/3/2/1", Title = "Letters", PartOf = partOf },
                () => new List<Manifestation>());

            var chain = new List<string>();
            var partOfHere = manifest.PartOf;
            while (partOfHere != null)
            {
                var collection = partOfHere.Should().ContainSingle().Subject.Should().BeOfType<Collection>().Subject;
                chain.Add(collection.Id);
                partOfHere = collection.PartOf;
            }
            return chain;
        }

        [Fact]
        public void Every_Level_Above_Is_Nested_In_The_One_Below()
        {
            // As the catalogue API gives them: a flat list, nearest first
            BuildChain(
                    Level("GALTON/3/2", "Letterbooks"),
                    Level("GALTON/3", "Correspondence"),
                    Level("GALTON", "Galton Papers"))
                .Should().Equal(Archives + "GALTON/3/2", Archives + "GALTON/3", Archives + "GALTON");
        }

        [Fact]
        public void The_Result_Is_The_Same_If_The_Catalogue_Nests_The_Levels()
        {
            var correspondence = Level("GALTON/3", "Correspondence");
            correspondence.PartOf = new[] { Level("GALTON", "Galton Papers") };
            var letterbooks = Level("GALTON/3/2", "Letterbooks");
            letterbooks.PartOf = new[] { correspondence };

            BuildChain(letterbooks)
                .Should().Equal(Archives + "GALTON/3/2", Archives + "GALTON/3", Archives + "GALTON");
        }

        [Fact]
        public void A_Level_That_Cannot_Be_A_Collection_Is_Skipped()
        {
            BuildChain(
                    Level(null, "A series with no reference"),
                    Level("GALTON/3", "Correspondence"),
                    Level("GALTON", "Galton Papers"))
                .Should().Equal(Archives + "GALTON/3", Archives + "GALTON");
        }

        [Fact]
        public void Nothing_Above()
        {
            BuildChain().Should().BeEmpty();
            BuildChain(null).Should().BeEmpty();
        }
    }
}
