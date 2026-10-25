using SlopChat.Services;

namespace SlopChat.Tests
{
  public class AspectRatioResolverTests
  {
    [Theory]
    [InlineData(1920, 1080, "16:9")]
    [InlineData(1080, 1920, "9:16")]
    [InlineData(1000, 1000, "1:1")]
    [InlineData(1280, 960, "4:3")]
    [InlineData(960, 1280, "3:4")]
    [InlineData(2560, 1080, "21:9")]
    [InlineData(1080, 1350, "4:5")]
    [InlineData(1350, 1080, "5:4")]
    [InlineData(1200, 800, "3:2")]
    [InlineData(800, 1200, "2:3")]
    public void Resolve_ReturnsClosestSupportedRatio(int width, int height, string expected)
    {
      Assert.Equal(expected, AspectRatioResolver.Resolve(width, height));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 100)]
    [InlineData(100, -1)]
    public void Resolve_NonPositiveDimensions_ReturnsNull(int width, int height)
    {
      Assert.Null(AspectRatioResolver.Resolve(width, height));
    }
  }
}
