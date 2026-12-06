using System.Buffers.Binary;
using System.Text;

namespace FileLibrary.Core;

public sealed record MusicMetadata(string Title="",string Artist="",string Album="");
public static class MediaMetadata
{
    public static MusicMetadata Read(string path,string extension)
    {
        if(extension is not ".mp3" and not ".flac")return new();
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        try{return extension==".mp3"?ReadMp3(stream):ReadFlac(stream);}
        catch(Exception ex) when(ex is EndOfStreamException or ArgumentException or OverflowException){return new();}
    }
    private static int SyncSafe(ReadOnlySpan<byte> b)=>(b[0]<<21)|(b[1]<<14)|(b[2]<<7)|b[3];
    private static MusicMetadata ReadMp3(FileStream stream)
    {
        if(stream.Length<10)return new();byte[] header=new byte[10];stream.ReadExactly(header);
        var values=new Dictionary<string,string>();
        if(Encoding.ASCII.GetString(header,0,3)=="ID3"&&header[3] is 3 or 4&&header[5]==0)
        {
            int size=SyncSafe(header.AsSpan(6,4));if(size<0||size>2*1024*1024||size>stream.Length-10)return new();
            byte[] body=new byte[size];stream.ReadExactly(body);int offset=0;
            while(offset+10<=body.Length)
            {
                string id=Encoding.ASCII.GetString(body,offset,4);if(id[0]=='\0')break;
                int length=header[3]==4?SyncSafe(body.AsSpan(offset+4,4)):BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(offset+4,4));
                if(length<=0||length>body.Length-offset-10)break;
                if(id is "TIT2" or "TPE1" or "TALB"&&body[offset+8]==0&&body[offset+9]==0)values[id]=Text(body.AsSpan(offset+10,length));
                offset+=10+length;
            }
        }
        if(values.Count==0&&stream.Length>=128)
        {
            stream.Position=stream.Length-128;byte[] v1=new byte[128];stream.ReadExactly(v1);
            if(Encoding.ASCII.GetString(v1,0,3)=="TAG")return new(Encoding.Latin1.GetString(v1,3,30).Trim('\0',' '),Encoding.Latin1.GetString(v1,33,30).Trim('\0',' '),Encoding.Latin1.GetString(v1,63,30).Trim('\0',' '));
        }
        return new(values.GetValueOrDefault("TIT2",""),values.GetValueOrDefault("TPE1",""),values.GetValueOrDefault("TALB",""));
    }
    private static string Text(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length<2)return "";var data=bytes[1..];
        string text=bytes[0] switch
        {
            0=>Encoding.Latin1.GetString(data),
            1=>data.Length>=2&&data[0]==0xFE&&data[1]==0xFF?Encoding.BigEndianUnicode.GetString(data[2..]):Encoding.Unicode.GetString(data.Length>=2&&data[0]==0xFF&&data[1]==0xFE?data[2..]:data),
            2=>Encoding.BigEndianUnicode.GetString(data),
            3=>Encoding.UTF8.GetString(data),
            _=>""
        };return text.Replace('\0',' ').Trim();
    }
    private static MusicMetadata ReadFlac(FileStream stream)
    {
        if(stream.Length<4)return new();byte[] magic=new byte[4];stream.ReadExactly(magic);if(Encoding.ASCII.GetString(magic)!="fLaC")return new();
        for(int i=0;i<100&&stream.Position+4<=stream.Length;i++)
        {
            byte[] head=new byte[4];stream.ReadExactly(head);int type=head[0]&0x7F;int size=(head[1]<<16)|(head[2]<<8)|head[3];
            if(size>stream.Length-stream.Position)return new();
            if(type==4&&size<=2*1024*1024)
            {
                byte[] payload=new byte[size];stream.ReadExactly(payload);var values=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);int p=0;
                int TakeInt(){if(p+4>payload.Length)throw new EndOfStreamException();int n=BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(p,4));p+=4;return n;}
                int vendor=TakeInt();if(vendor<0||vendor>payload.Length-p)return new();p+=vendor;int count=TakeInt();if(count<0||count>10000)return new();
                for(int j=0;j<count;j++){int len=TakeInt();if(len<0||len>payload.Length-p)break;string pair=Encoding.UTF8.GetString(payload,p,len);p+=len;int equal=pair.IndexOf('=');if(equal>0)values.TryAdd(pair[..equal],pair[(equal+1)..]);}
                return new(values.GetValueOrDefault("TITLE",""),values.GetValueOrDefault("ARTIST",""),values.GetValueOrDefault("ALBUM",""));
            }
            stream.Seek(size,SeekOrigin.Current);if((head[0]&0x80)!=0)break;
        }
        return new();
    }
}
