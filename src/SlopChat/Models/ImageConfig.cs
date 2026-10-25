using System.Text.Json.Serialization;

namespace SlopChat.Models
{
  public class ImageConfig
  {
    [JsonPropertyName("aspect_ratio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AspectRatio { get; init; }
  }
}
