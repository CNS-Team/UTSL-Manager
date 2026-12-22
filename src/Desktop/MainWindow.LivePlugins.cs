using Avalonia.Controls;
using Avalonia.Interactivity;

namespace UTSLManager.Desktop;

public sealed partial class MainWindow {
    string? pluginTicket;
    void CancelPluginPreview() {
        if (pluginTicket!=null) LiveDetail.Text="已取消上一次预检，请重新检查。";
        pluginTicket=null;
        LiveConfirm.IsVisible=false;
    }

    async void LivePluginClick(object? sender,RoutedEventArgs e) {
        if (sender is not Button { Tag: string action }) return;
        var target=RuntimeTarget;
        var choice=ArtifactList.SelectedItem as ArtifactChoice;
        if (runtimeDirty) { LibraryMessage("请先保存或放弃此服未保存的插件选版。",true); return; }
        if (!await BeginLibraryOperation("正在核对插件与运行实例…",false)) return;
        try {
            var ticket=pluginTicket;
            CancelPluginPreview();
            if (action=="confirm") {
                if (ticket==null) throw new IOException("请重新检查");
                LiveDetail.Text="正在逐服执行，已提交的任务请勿重复操作。";
                var result=await LibraryRequest(new("live-confirm",Value:ticket),600_000);
                await LoadRuntimeTarget();
                LiveDetail.Text=result.Message;
                LibraryMessage("执行完毕，逐服结果见插件维护。");
                return;
            }
            if (action is "install" or "update" or "staged") {
                if(choice is not { Available:true }) throw new IOException("请先在左侧高亮选择已收录的 DLL 版本。");
                if(action!="update" && target==null) throw new IOException("请选择安装目标服。");
                var preview=await LibraryRequest(new("live-"+action,target?.Profile.Id,Json.Encode(choice.Artifact)),120_000);
                if (ArtifactList.SelectedItem!=choice || RuntimeTarget?.Profile.Id!=target?.Profile.Id)
                    throw new IOException("预检时所选插件或服务器已变化，请重新检查。");
                pluginTicket=preview.Path ?? throw new IOException("后台未返回确认号，请更新管理器后台。");
                LiveDetail.Text=$"{choice.Artifact.FileName} · {choice.Artifact.Sha256[..12]}\n{preview.Message}\n确认仅作用于本次预检列出的服。";
                LiveConfirm.IsVisible=true;
                LibraryMessage("请核对目标服和版本，4 分钟内确认。");
                return;
            }
            if(target==null) throw new IOException("请选择目标服。");
            var state=await LibraryRequest(new("live-"+action,target.Profile.Id,
                action=="status" && choice!=null ? Json.Encode(choice.Artifact) : null,Identity:target.Identity));
            LiveDetail.Text=state.Message;
            LibraryMessage("已读取目标服的插件维护状态。");
        }
        catch(Exception error) {
            if (action=="confirm") await LoadRuntimeTarget();
            LiveDetail.Text=error.Message;
            LibraryMessage("插件操作未完成，请查看维护结果。",true);
        }
        finally {
            EndLibraryOperation();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                if (LiveConfirm.IsVisible) LiveConfirm.BringIntoView();
                else LiveDetail.BringIntoView();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }
}
