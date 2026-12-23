using FluentAssertions;
using Wellcome.Dds.Catalogue;
using Xunit;

namespace Wellcome.Dds.Tests.Catalogue
{
    public class WorkExtensionsTests
    {
        [Fact]
        public void GetParentId_Is_The_Nearest_Of_The_Levels_Above()
        {
            // The catalogue API gives every level above the work, nearest first
            var work = new Work
            {
                ReferenceNumber = "GALTON/3/2/1",
                PartOf = new[]
                {
                    new Work { Id = "letterbooks", ReferenceNumber = "GALTON/3/2" },
                    new Work { Id = "correspondence", ReferenceNumber = "GALTON/3" },
                    new Work { Id = "galton", ReferenceNumber = "GALTON" }
                }
            };

            work.GetParentId().Should().Be("letterbooks");
        }

        [Fact]
        public void GetParentId_Is_Null_At_The_Top()
        {
            new Work().GetParentId().Should().BeNull();
            new Work { PartOf = new Work[0] }.GetParentId().Should().BeNull();
        }
    }
}
