using System.Collections;
using System.Reflection;
using System.Windows;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class V070ReviewFixSmoke
{
    private const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    private static T Field<T>(object owner,string name)=>(T)owner.GetType().GetField(name,Private)!.GetValue(owner)!;
    private static object? Call(object owner,string name,params object[] args)=>owner.GetType().GetMethods(Private)
        .Single(method=>method.Name==name && method.GetParameters().Length==args.Length).Invoke(owner,args);

    internal static async Task Privacy(MainWindow main,LibraryStore store,SourceRoot source,Action<bool,string> check)
    {
        var scopeType=typeof(MainWindow).GetNestedType("Scope",BindingFlags.NonPublic)!;
        var scope=Activator.CreateInstance(scopeType,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public,null,
            [source.Name,null,source.Id,null,null,null,null],null)!;
        foreach(var kind in new string?[]{null,"image"})
        {
            IReadOnlyList<FileItem>? found=null;
            await (Task)Call(main,"FolderAction",scope,kind!,new Action<IReadOnlyList<FileItem>>(files=>found=files))!;
            check(found is {Count:1} && found.All(file=>file.SourceId==source.Id),"review: private folder batch action preserves exclusive scope ("+(kind??"all")+")");
        }
        bool late=false;
        var pending=(Task)Call(main,"FolderAction",scope,null!,new Action<IReadOnlyList<FileItem>>(_=>late=true))!;
        Call(main,"SetPrivacyMode",false,false);
        await pending;
        check(!late,"review: folder action completion is discarded after vault exit");
        Call(main,"ShowAudioInbox");
        var normalAudio=Field<Window>(main,"_audioInboxWindow");
        Call(main,"OpenSecondaryWindow",scope);
        var child=Field<IList>(main,"_secondaryWindows").Cast<MainWindow>().Single();
        try
        {
            Call(child,"SetPrivacyMode",true,false);
            check(Field<bool>(main,"_privacyMode") && Field<bool>(child,"_privacyMode"),"review: secondary vault toggle synchronizes all library windows");
            check(!normalAudio.IsLoaded && Field<Window?>(main,"_audioInboxWindow") is null,"review: entering vault closes normal audio inbox");
            Call(main,"ShowAudioInbox"); Call(child,"ShowAudioInbox");
            var mainAudio=Field<Window>(main,"_audioInboxWindow");
            var childAudio=Field<Window>(child,"_audioInboxWindow");
            check(Field<bool>(mainAudio,"privacyMode") && Field<bool>(childAudio,"privacyMode") && childAudio.Owner==child,
                "review: each library window owns an inbox in its current privacy scope");
            var files=store.GetAllResults(new(SourceId:source.Id,PrivacyMode:true));
            typeof(MainWindow).GetField("_cutFiles",Private)!.SetValue(main,store.PrepareRecycleBatch(files));
            child.Hide();
            check(!Field<bool>(main,"_privacyMode") && !Field<bool>(child,"_privacyMode") && Field<object?>(main,"_cutFiles") is null,
                "review: hiding secondary locks all windows and clears shared application cut state without OS clipboard access");
            check(Field<Window?>(main,"_audioInboxWindow") is null && Field<Window?>(child,"_audioInboxWindow") is null
                && !mainAudio.IsVisible && !childAudio.IsVisible,
                $"review: vault lock closes all private audio windows (mainLoaded={mainAudio.IsLoaded},childLoaded={childAudio.IsLoaded})");
            foreach(var window in new[]{main,child})
                foreach(var name in new[]{"_backHistory","_forwardHistory"})
                    check(Field<IList>(window,name).Cast<object>().All(location=>!((SearchRequest)location.GetType().GetProperty("Request")!.GetValue(location)!).PrivacyMode),
                        "review: synchronized vault lock purges private history in "+name);
            child.Show();
        }
        finally { child.Close(); }
        Call(main,"SetPrivacyMode",true,false);
        await (Task)Call(main,"SearchAsync",true)!;
    }
}
