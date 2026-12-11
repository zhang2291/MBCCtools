
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MBCCtools.Recorder;
public sealed partial class MainWindow
{
    private void RefreshEntryLabel()
    {
        var entryStep=project.Steps.FirstOrDefault(s=>s.Id==project.Start)??project.Steps.FirstOrDefault();
        Get<TextBlock>("EntryLabel").Text=entryStep is null?"任务入口：默认第一步":"任务入口："+entryStep.Title;
    }

    private void RefreshDraftRoutes()
    {
        var next=Get<StackPanel>("SuccessChoices");
        var failure=Get<StackPanel>("RecoveryChoices");
        next.Children.Clear();failure.Children.Clear();
        if(current is not {} step)return;
        var index=project.Steps.IndexOf(step);
        if(index<0)return;
        Build(next,false);
        Build(failure,true);

        void Build(StackPanel pane,bool recovery)
        {
            var ids=project.Targets(step,recovery,index);
            bool auto=!recovery&&step.NextSteps is null&&step.Success==-1;
            var byId=project.Steps.ToDictionary(s=>s.Id);
            TextBlock Tip(string s)=>new(){Text=s,Classes={"MutedText"},TextWrapping=TextWrapping.Wrap};
            void Save(int[] targets)
            {
                if(!ReferenceEquals(current,step)||recording)return;
                Project.SetTargets(step,recovery,targets);dirty=true;RefreshDraftRoutes();
            }
            if(auto)pane.Children.Add(Tip(ids.Length==0?"列表下一步（末尾则结束）":"默认走列表下一步"));
            else if(ids.Length==0)pane.Children.Add(Tip(recovery?"无补救步骤，异常时停止":"执行完这一步就结束"));
            if(ids.Length>1)pane.Children.Add(Tip("按从上到下的顺序检查，先识别到哪个就走哪个。"));
            bool blocked=false;
            for(int i=0;i<ids.Length;i++){
                int indexInRoute=i;
                var target=byId.GetValueOrDefault(ids[i]);
                var label=i+1+". "+(target?.Title??"找不到该步骤");
                var name=new TextBlock{Text=label,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
                ToolTip.SetTip(name,label);
                var row=new Grid{ColumnDefinitions=new("*,Auto")};row.Children.Add(name);
                var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=3};Grid.SetColumn(actions,1);row.Children.Add(actions);
                if(ids.Length>1){Action("↑",-1);Action("↓",1);}
                var remove=Button("×","移除，不删除步骤");
                remove.Click+=(_,_)=>Save(ids.Where((_,k)=>k!=indexInRoute).ToArray());actions.Children.Add(remove);
                pane.Children.Add(row);
                blocked|=i+1<ids.Length&&target?.Kind=="DirectHit";
                void Action(string caption,int direction){
                    var b=Button(caption,direction<0?"上移，优先检查":"下移，稍后检查");
                    b.IsEnabled=indexInRoute+direction>=0&&indexInRoute+direction<ids.Length;
                    b.Click+=(_,_)=>{
                        var reordered=(int[])ids.Clone();var to=indexInRoute+direction;
                        (reordered[to],reordered[indexInRoute])=(reordered[indexInRoute],reordered[to]);Save(reordered);
                    };
                    actions.Children.Add(b);
                }
            }
            if(blocked)pane.Children.Add(Tip("有步骤设为「不识别」，会挡住后面的步骤。给它加识别条件，或把它移到最后兜底。"));
            var remaining=project.Steps.Where(x=>!ids.Contains(x.Id)).Select(x=>new Choice<int>(x.Id,x.Label+(x==step?"（循环）":""))).ToArray();
            var bar=new WrapPanel{ItemSpacing=5,LineSpacing=4};
            var add=Button(recovery?"＋ 添加补救步骤":"＋ 添加下一步",recovery?"选择一个步骤用于异常处理":"添加后，按顺序识别，并只执行先命中的步骤");
            add.Name=recovery?"AddRecoveryChoice":"AddSuccessChoice";
            add.IsEnabled=remaining.Length>0;
            var combo=new ComboBox{ItemsSource=remaining,PlaceholderText="选择步骤…",IsVisible=false,HorizontalAlignment=HorizontalAlignment.Stretch,Name=recovery?"ChooseRecoveryStep":"ChooseSuccessStep"};
            add.Click+=(_,_)=>{combo.IsVisible=!combo.IsVisible;if(combo.IsVisible){combo.Focus();combo.IsDropDownOpen=true;}};
            combo.SelectionChanged+=(_,_)=>{if(combo.SelectedItem is Choice<int> x)Save([..ids,x.Base]);};
            bar.Children.Add(add);
            if(!recovery&&ids.Length>0){
                var stop=Button("设为结束","执行完当前步骤就结束，不会继续执行列表中后面的步骤。");
                stop.Click+=(_,_)=>Save([]);bar.Children.Add(stop);
            }
            if(!recovery&&!auto){
                var reset=Button("按列表顺序","清除手动去向，恢复默认列表下一步");
                reset.Click+=(_,_)=>{if(current!=step||recording)return;step.NextSteps=null;step.Success=-1;dirty=true;RefreshDraftRoutes();};
                bar.Children.Add(reset);
            }
            pane.Children.Add(bar);pane.Children.Add(combo);
        }

        static Button Button(string text,string tip){
            var b=new Button{Content=text,Classes={"SecondaryBtn"},Padding=new Thickness(6,3)};
            ToolTip.SetTip(b,tip);return b;
        }
    }
}
