using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Text.Json;

namespace MBCCtools.Recorder;
internal sealed class ExistingPipelineWindow:Window
{
    private readonly ExistingPipeline doc;
    private readonly string source;
    private readonly TextBox filter=new(){Watermark="按节点名搜索…"};
    private readonly ListBox nodes=new();
    private readonly ComboBox fields=new(){HorizontalAlignment=HorizontalAlignment.Stretch};
    private readonly TextBlock overview=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock tip=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBox value=new(){AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=112};
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly Button save=new(){Content="另存副本",IsEnabled=false};
    private readonly Button apply=new(){Content="记下这项修改",IsEnabled=false};
    private readonly ComboBox candidate=new(){MinWidth=220,PlaceholderText="选择当前文件中的节点"};
    private readonly StackPanel routeTools=new(){Orientation=Orientation.Horizontal,Spacing=6,IsVisible=false};
    private bool syncing,dirty;
    private string inputMode="json";
    private string shown="";

    public ExistingPipelineWindow(ExistingPipeline pipeline,string sourcePath,string? focus=null)
    {
        doc=pipeline;source=sourcePath;
        Title="修改已有 Pipeline · "+Path.GetFileName(sourcePath);
        Width=980;Height=700;MinWidth=770;MinHeight=535;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var shell=new Grid{ColumnDefinitions=new("255,14,*"),RowDefinitions=new("*,Auto"),Margin=new Thickness(20)};
        var left=new Grid{RowDefinitions=new("Auto,*")};
        left.Children.Add(filter);left.Children.Add(nodes);Grid.SetRow(nodes,1);
        shell.Children.Add(left);
        var editor=new StackPanel{Spacing=9};
        editor.Children.Add(new TextBlock{Text="先看接在哪，再改值",FontSize=21,FontWeight=FontWeight.SemiBold});
        editor.Children.Add(new TextBlock{Text="只显示当前文件内的前后关系。跨文件目标保留名字，不会当成坏节点删掉。",TextWrapping=TextWrapping.Wrap});
        editor.Children.Add(new Border{Background=new SolidColorBrush(Color.Parse("#F0EDFF")),CornerRadius=new CornerRadius(8),Padding=new Thickness(12),Child=overview});
        editor.Children.Add(new TextBlock{Text="选一个常用字段，只改它的值。"});
        editor.Children.Add(fields);editor.Children.Add(tip);
        var append=new Button{Content="加入候选"};var up=new Button{Content="↑"};var down=new Button{Content="↓"};
        ToolTip.SetTip(up,"把光标所在的候选往前移，优先检查。");
        ToolTip.SetTip(down,"把光标所在的候选往后移。");
        candidate.ItemsSource=doc.NodeNames;
        routeTools.Children.Add(candidate);routeTools.Children.Add(append);routeTools.Children.Add(up);routeTools.Children.Add(down);
        append.Click+=(_,_)=>{if(candidate.SelectedItem is string n){value.Text=string.IsNullOrWhiteSpace(value.Text)?n:value.Text!.TrimEnd() + "\n" + n;value.CaretIndex=value.Text!.Length;value.Focus();}};
        up.Click+=(_,_)=>MoveLine(-1);down.Click+=(_,_)=>MoveLine(1);
        editor.Children.Add(routeTools);editor.Children.Add(value);editor.Children.Add(apply);editor.Children.Add(status);
        var scroll=new ScrollViewer{Content=editor,VerticalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Auto};
        shell.Children.Add(scroll);Grid.SetColumn(scroll,2);
        var bar=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Spacing=9,Margin=new Thickness(0,12,0,0)};
        var cancel=new Button{Content="关闭"};bar.Children.Add(cancel);bar.Children.Add(save);
        shell.Children.Add(bar);Grid.SetRow(bar,1);Grid.SetColumnSpan(bar,3);
        Content=shell;save.Classes.Add("primary");
        filter.TextChanged+=(_,_)=>Fill();
        nodes.SelectionChanged+=(_,_)=>SelectNode();
        fields.SelectionChanged+=(_,_)=>SelectField();
        value.TextChanged+=(_,_)=>{if(!syncing)apply.IsEnabled=fields.SelectedItem is ExistingPipeline.Field&&value.Text!=shown;};
        apply.Click+=(_,_)=>Apply();
        save.Click+=async (_,_)=>await SaveCopy();
        cancel.Click+=(_,_)=>Close();
        Closing+=(_,e)=>{
            if(!dirty&&value.Text==shown)return;
            // Closing never changes the source file; keep pending data only in this window.
            e.Cancel=true;
            _=ConfirmClose();
        };
        Fill();
        if(focus is not null&&nodes.Items.Cast<string>().Contains(focus))nodes.SelectedItem=focus;
    }
    private void Fill()
    {
        var match=filter.Text?.Trim()??"";
        var prev=nodes.SelectedItem as string;
        nodes.ItemsSource=doc.NodeNames.Where(n=>n.Contains(match,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(prev is not null&&nodes.Items.Cast<string>().Contains(prev))nodes.SelectedItem=prev;
        else nodes.SelectedIndex=nodes.ItemCount>0?0:-1;
    }
    private void SelectNode()
    {
        try{
            if(nodes.SelectedItem is not string n){fields.ItemsSource=null;overview.Text="没有匹配的节点。";SelectField();return;}
            overview.Text=doc.RouteOverview(n);
            fields.ItemsSource=doc.Fields(n);fields.SelectedIndex=0;
        }catch(Exception e){status.Text=e.Message;fields.ItemsSource=null;SelectField();}
    }
    private void MoveLine(int delta)
    {
        if(inputMode!="route")return;
        var raw=(value.Text??"").Replace("\r\n","\n");
        int caret=Math.Min(value.CaretIndex,raw.Length);
        var lines=raw.Split('\n');
        int i=raw.Take(caret).Count(c=>c=='\n'),j=i+delta;
        if(j<0||j>=lines.Length)return;
        (lines[i],lines[j])=(lines[j],lines[i]);value.Text=string.Join("\n",lines);
        value.CaretIndex=lines.Take(j).Sum(s=>s.Length+1);value.Focus();
    }
    private void SelectField()
    {
        syncing=true;inputMode="json";routeTools.IsVisible=false;
        try{
            if(nodes.SelectedItem is string n&&fields.SelectedItem is ExistingPipeline.Field f){
                var raw=doc.GetValue(n,f);
                tip.Text=f.Hint+(raw.Exists?"":"（这个字段原来没有设置。）");
                shown=raw.Value;
                using var parsed=JsonDocument.Parse(raw.Value,new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true});
                var v=parsed.RootElement;
                if(f.Name is "next" or "on_error"){
                    if(v.ValueKind==JsonValueKind.String||v.ValueKind==JsonValueKind.Array&&v.EnumerateArray().All(x=>x.ValueKind==JsonValueKind.String)){
                        inputMode="route";routeTools.IsVisible=true;
                        shown=v.ValueKind==JsonValueKind.String?v.GetString()??"":string.Join("\n",v.EnumerateArray().Select(x=>x.GetString()));
                        tip.Text="每行一个候选，越靠上越先检查。可选节点加入，或用 ↑ / ↓ 调整；保留原有 [JumpBack] 等标记。";
                    }else tip.Text="这是带特殊配置的路线，原样显示为 JSON，不自动改成普通候选。";
                }else if(f.Name is "expected" or "template" && v.ValueKind==JsonValueKind.String){
                    inputMode="text";shown=v.GetString()??"";
                    tip.Text=f.Name=="expected"?"直接输入文字或原有正则，不用写引号。":"直接输入模板相对于 image 文件夹的路径。";
                }
                value.Text=shown;value.IsEnabled=true;
            }else{shown="";value.Text="";tip.Text="";value.IsEnabled=false;}
            apply.IsEnabled=false;
        }catch(Exception e){status.Text=e.Message;value.IsEnabled=false;apply.IsEnabled=false;}
        finally{syncing=false;}
    }
    private void Apply()
    {
        if(nodes.SelectedItem is not string n||fields.SelectedItem is not ExistingPipeline.Field f)return;
        try{
            var input=value.Text??"";
            var serialized=inputMode switch{
                "route"=>JsonSerializer.Serialize(input.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries),Project.Json),
                "text"=>JsonSerializer.Serialize(input,Project.Json),
                _=>input
            };
            doc.SetValue(n,f,serialized);
            dirty=true;save.IsEnabled=true;shown=value.Text??"";apply.IsEnabled=false;
            overview.Text=doc.RouteOverview(n);
            status.Text=$"已修改副本中的「{n}」→ {f.Name}。原文件未动。";
        }catch(JsonException){status.Text="这段值不是有效 JSON。文字用双引号，多项用方括号。";}
        catch(Exception e){status.Text=e.Message;}
    }
    private async Task SaveCopy()
    {
        if(value.Text!=shown){Apply();if(value.Text!=shown)return;}
        var f=await StorageProvider.SaveFilePickerAsync(new(){Title="保存 Pipeline 副本",SuggestedFileName=Path.GetFileNameWithoutExtension(source)+".待审阅",DefaultExtension="json",ShowOverwritePrompt=false,
            FileTypeChoices=[new FilePickerFileType("Pipeline JSON"){Patterns=["*.json","*.jsonc"]}]});
        if(f?.TryGetLocalPath() is not {} name)return;
        if(string.Equals(Path.GetFullPath(name),Path.GetFullPath(source),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){
            status.Text="为了保护原文件，请选择另一个文件名或目录。";return;
        }
        try{
            await MainWindow.WriteAtomic(f,async stream=>await stream.WriteAsync(doc.Content),overwrite:false);
            dirty=false;status.Text="已另存副本。请对照修改，确认后再手动替换。别把同节点名的两份文件一起放进 pipeline。";
        }catch(Exception e){status.Text=e.Message;}
    }
    private async Task ConfirmClose()
    {
        var yes=new Button{Content="放弃未另存的修改"};var no=new Button{Content="继续编辑"};
        var pane=new StackPanel{Margin=new Thickness(18),Spacing=12};
        pane.Children.Add(new TextBlock{Text="修改只在当前窗口，原 Pipeline 未改。",TextWrapping=TextWrapping.Wrap});
        var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=9};row.Children.Add(yes);row.Children.Add(no);pane.Children.Add(row);
        var dialog=new Window{Title="关闭副本",Width=400,Height=150,Content=pane,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        yes.Click+=(_,_)=>dialog.Close(true);no.Click+=(_,_)=>dialog.Close(false);
        if(await dialog.ShowDialog<bool>(this)){dirty=false;shown=value.Text??"";Close();}
    }
}
