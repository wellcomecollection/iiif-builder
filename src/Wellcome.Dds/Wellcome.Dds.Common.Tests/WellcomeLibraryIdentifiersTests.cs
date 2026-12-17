using System;
using FluentAssertions;
using Xunit;

namespace Wellcome.Dds.Common.Tests
{
    public class WellcomeLibraryIdentifiersTests
    {
        [Theory]
        [InlineData("b12345672")]
        [InlineData(".b12345672")]
        [InlineData("B12345672")]
        [InlineData(".B12345672")]
        [InlineData(".b123456721231")]
        [InlineData("b123456721231")]
        [InlineData("B123456721231")]
        public void GetNormalisedBNumber_ReturnsNormalisedbNumber_IfValid(string bNumber)
        {
            // Arrange
            const string normalised = "b12345672";
            
            // Act
            var result = WellcomeLibraryIdentifiers.GetNormalisedBNumber(bNumber, true);
            
            // Assert
            result.Should().Be(normalised);
        }

        [Theory]
        [InlineData("b2914615x")]
        [InlineData("B2914615X")]
        [InlineData("b2914615X")]
        [InlineData(".B2914615X")]
        public void GetNormalisedBNumber_Accepts_An_Upper_Case_X_Check_Digit(string bNumber)
        {
            WellcomeLibraryIdentifiers.GetNormalisedBNumber(bNumber, true).Should().Be("b2914615x");
        }

        [Fact]
        public void GetNormalisedBNumber_ThrowsOnInvalidChecksum_IfSpecified()
        {
            // Arrange
            const string bNumber = "b12345671";
            
            // Act
            Action action = () => WellcomeLibraryIdentifiers.GetNormalisedBNumber(bNumber, true);
            
            // Assert
            action.Should().Throw<ArgumentException>();
        }
        
        [Fact]
        public void GetNormalisedBNumber_ReturnsNull_IfNotValid()
        {
            // Act
            var result = WellcomeLibraryIdentifiers.GetNormalisedBNumber("foo", true);
            
            // Assert
            result.Should().BeNull();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("123456")]
        [InlineData("12345678")]
        public void GetExpectedBNumberCheckDigit_Throws_IfWrongLength(string number)
        {
            Action action = () => WellcomeLibraryIdentifiers.GetExpectedBNumberCheckDigit(number);
            action.Should().Throw<ArgumentException>();
        }

        [Theory]
        [InlineData("2247126", '1')]
        [InlineData("1833064", '2')]
        [InlineData("1939460", '3')]
        [InlineData("1949883", '4')]
        [InlineData("1923597", '5')]
        [InlineData("1944099", '6')]
        [InlineData("1885421", '7')]
        [InlineData("1947411", '8')]
        [InlineData("2010965", '9')]
        [InlineData("1847424", 'x')]
        public void GetExpectedBNumberCheckDigit_Correct(string number, char checkDigit) 
            => WellcomeLibraryIdentifiers.GetExpectedBNumberCheckDigit(number).Should().Be(checkDigit);

        
        [Theory]
        [InlineData("hqxrz7dq")]
        [InlineData("drvfa8hy")]
        [InlineData("fdgm6279")]
        [InlineData("xf54ua4z")]
        [InlineData("trzsg9gu")]
        [InlineData("teq32cjd")]
        [InlineData("shfw74xb")]
        [InlineData("qmu9be6d")]
        [InlineData("cuw9y9vp")]
        [InlineData("acrxt93t")]
        [InlineData("b1234567")] // 
        public void WorkIdentifiers_Recognised(string s)
        {
            WellcomeLibraryIdentifiers.MayBeWorkIdentifier(s).Should().BeTrue();
        }
        
        
        [Theory]
        [InlineData("acr0t93t")]
        [InlineData("uw9y9vp")]
        [InlineData("acrxt93ta")]
        [InlineData("b12345672")]
        public void Non_WorkIdentifiers_Recognised(string s)
        {
            WellcomeLibraryIdentifiers.MayBeWorkIdentifier(s).Should().BeFalse();
        }

        [Theory]
        [InlineData("in00012345")]
        [InlineData("in00008747836")]
        [InlineData("in12345")]
        public void IsFolioInstanceHrid_True_For_Hrid_Shape(string id)
        {
            id.IsFolioInstanceHrid().Should().BeTrue();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("IN00012345")]          // lowercase only
        [InlineData("in1234")]              // too short
        [InlineData("in00012345_0001")]     // a volume within an HRID package, not the HRID
        [InlineData("in00012345\n")]
        [InlineData(" in00012345")]
        [InlineData("ho00012345")]          // another FOLIO record type
        [InlineData("b12345672")]
        [InlineData("PPCRI/D/4/2")]
        [InlineData("INV/1/2")]
        public void IsFolioInstanceHrid_False_For_Anything_Else(string id)
        {
            id.IsFolioInstanceHrid().Should().BeFalse();
        }
    }
}