namespace SlopChat.Services
{
  public static class AspectRatioResolver
  {
    private static readonly (string Name, double Ratio)[] SupportedRatios =
    [
      ("1:1", 1.0),
      ("2:3", 2.0 / 3.0),
      ("3:2", 3.0 / 2.0),
      ("3:4", 3.0 / 4.0),
      ("4:3", 4.0 / 3.0),
      ("4:5", 4.0 / 5.0),
      ("5:4", 5.0 / 4.0),
      ("9:16", 9.0 / 16.0),
      ("16:9", 16.0 / 9.0),
      ("21:9", 21.0 / 9.0)
    ];

    public static string? Resolve(int width, int height)
    {
      if(width <= 0 || height <= 0)
      {
        return null;
      }

      double sourceLog = Math.Log((double)width / height);
      return SupportedRatios.MinBy(candidate => Math.Abs(sourceLog - Math.Log(candidate.Ratio))).Name;
    }
  }
}
