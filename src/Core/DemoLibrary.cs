using System.Text;

namespace FileLibrary.Core;

public static class DemoLibrary
{
    public static void Ensure(LibraryStore store)
    {
        if(store.GetNodes().Count>0)return;
        string root=Path.Combine(store.DataDirectory,"演示素材");string m=Path.Combine(root,"M盘示例"),j=Path.Combine(root,"J盘示例");
        foreach(var p in new[]{Path.Combine(m,"角色原画"),Path.Combine(j,"角色参考"),Path.Combine(m,"音乐收藏"),Path.Combine(j,"音乐收藏"),Path.Combine(j,"项目文档")})Directory.CreateDirectory(p);
        Image(Path.Combine(m,"角色原画","星空旅人 · 原图.bmp"),0);Image(Path.Combine(m,"角色原画","庭院午后.bmp"),1);Image(Path.Combine(m,"角色原画","海边记忆.bmp"),2);
        Image(Path.Combine(j,"角色参考","星空旅人 · 色彩参考.bmp"),3);Image(Path.Combine(j,"角色参考","森林光影.bmp"),4);Image(Path.Combine(j,"角色参考","星空旅人 · 草稿.bmp"),5);
        Wave(Path.Combine(m,"音乐收藏","星空序曲.wav"),440);Wave(Path.Combine(j,"音乐收藏","庭院小调.wav"),523.25);
        File.WriteAllText(Path.Combine(j,"项目文档","资料库使用说明.txt"),"这是程序生成的演示资料。来源名称中的 M/J 是示例，不是你的实际磁盘。\n正式库与演示库独立保存。\n试试搜索：星空、星空 -草稿、原图；也可以筛选图片或音乐。",Encoding.UTF8);
        var image=store.AddNode("图像");var character=store.AddNode("角色素材",image.Id);var music=store.AddNode("音乐");var soundtrack=store.AddNode("演示音乐",music.Id);var documents=store.AddNode("文档");
        var sources=new[]{store.AddSource(character.Id,Path.Combine(m,"角色原画"),"M盘 · 角色原画"),store.AddSource(character.Id,Path.Combine(j,"角色参考"),"J盘 · 角色参考"),store.AddSource(soundtrack.Id,Path.Combine(m,"音乐收藏"),"M盘 · 音乐收藏"),store.AddSource(soundtrack.Id,Path.Combine(j,"音乐收藏"),"J盘 · 音乐收藏"),store.AddSource(documents.Id,Path.Combine(j,"项目文档"),"J盘 · 项目文档")};
        foreach(var s in sources)store.ScanSourceAsync(s.Id).GetAwaiter().GetResult();
        store.SetTags(Path.Combine(m,"角色原画","星空旅人 · 原图.bmp"),"角色参考 原图 星空");
        store.SaveSearch("星空素材",new SearchRequest(Query:"星空 -草稿",Kind:"image"));
    }
    private static void Image(string path,int style)
    {
        const int width=480,height=300;using var stream=File.Create(path);using var w=new BinaryWriter(stream);
        int stride=(width*3+3)&~3;w.Write((ushort)0x4D42);w.Write(54+stride*height);w.Write(0);w.Write(54);w.Write(40);w.Write(width);w.Write(height);w.Write((ushort)1);w.Write((ushort)24);w.Write(0);w.Write(stride*height);w.Write(2835);w.Write(2835);w.Write(0);w.Write(0);
        var palette=new (int R,int G,int B)[]{(48,62,103),(117,147,116),(61,132,155),(99,80,144),(58,106,82),(129,121,112)};
        var color=palette[style];for(int y=height-1;y>=0;y--)for(int x=0;x<width;x++)
        {
            double light=.62+.36*(1.0-y/(double)height);int r=(int)(color.R*light),g=(int)(color.G*light),b=(int)(color.B*light);
            if(style is 0 or 3&&((x*31+y*17)%997)<4&&y<180){r=230;g=228;b=211;}
            double hill=210+30*Math.Sin(x*.012+style);if(y>hill){r=(int)(r*.62);g=(int)(g*.68);b=(int)(b*.72);}
            if(Math.Pow((x-330)/58.0,2)+Math.Pow((y-83)/58.0,2)<1){r=220;g=206;b=165;}
            if(y>130&&y<268&&Math.Abs(x-(150+18*Math.Sin(y*.02)))<12){r=32;g=39;b=42;}
            w.Write((byte)b);w.Write((byte)g);w.Write((byte)r);
        }
    }
    private static void Wave(string path,double frequency)
    {
        const int sampleRate=22050,samples=11025;using var stream=File.Create(path);using var w=new BinaryWriter(stream);w.Write(Encoding.ASCII.GetBytes("RIFF"));w.Write(36+samples*2);w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));w.Write(16);w.Write((short)1);w.Write((short)1);w.Write(sampleRate);w.Write(sampleRate*2);w.Write((short)2);w.Write((short)16);w.Write(Encoding.ASCII.GetBytes("data"));w.Write(samples*2);
        for(int i=0;i<samples;i++)w.Write((short)(Math.Sin(2*Math.PI*frequency*i/sampleRate)*1500*Math.Sin(Math.PI*i/samples)));
    }
}
