using System.Linq;
using FluentAssertions;
using Wellcome.Dds.Catalogue;
using Xunit;

namespace Wellcome.Dds.Tests.Catalogue
{
    public class WorkExtensionsTests
    {
        private static Work Level(string id, params Work[] partOf) => new() { Id = id, PartOf = partOf };

        // As the catalogue API gives it now
        private static Work Flat() =>
            Level("letters", Level("letterbooks"), Level("correspondence"), Level("galton"));

        // As it used to be
        private static Work Nested() =>
            Level("letters", Level("letterbooks", Level("correspondence", Level("galton"))));

        [Fact]
        public void GetAncestors_Is_The_Same_For_Flat_And_Nested()
        {
            var expected = new[] { "letterbooks", "correspondence", "galton" };

            Flat().GetAncestors().Select(w => w.Id).Should().Equal(expected);
            Nested().GetAncestors().Select(w => w.Id).Should().Equal(expected);
        }

        [Fact]
        public void GetAncestors_Does_Not_Loop_For_Ever()
        {
            var work = new Work { Id = "ouroboros" };
            work.PartOf = new[] { work };

            work.GetAncestors().Should().HaveCount(50);
        }

        [Fact]
        public void GetAncestors_Is_Empty_At_The_Top()
        {
            new Work().GetAncestors().Should().BeEmpty();
            Level("galton").GetAncestors().Should().BeEmpty();
        }

        [Fact]
        public void GetParentId_Is_The_Nearest_Level_With_An_Id()
        {
            Flat().GetParentId().Should().Be("letterbooks");
            Nested().GetParentId().Should().Be("letterbooks");
            // a series that is only a title
            Level("letters", new Work { Title = "Series" }, Level("letterbooks", Level("galton")))
                .GetParentId().Should().Be("letterbooks");
        }

        [Fact]
        public void GetParentId_Is_Null_At_The_Top()
        {
            new Work().GetParentId().Should().BeNull();
            new Work { PartOf = new Work[0] }.GetParentId().Should().BeNull();
        }
    }
}
