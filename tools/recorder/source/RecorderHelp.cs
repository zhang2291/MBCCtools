using System.Text.Json;

namespace MBCCtools.Recorder;
internal static class RecorderHelp
{
    internal static string NormalizedEntry(string? entry)
    {
        var value=entry?.Trim()??"";
        return string.IsNullOrWhiteSpace(value)||value.IndexOfAny(['\r','\n','/','\\',':'])>=0?"录制_领取奖励":value;
    }
    internal static string TaskSnippet(string? entry)
    {
        var id=NormalizedEntry(entry);
        return JsonSerializer.Serialize(new {name=id,entry=id,resource=new[]{"官服"},default_check=false}, Project.Json);
    }
}