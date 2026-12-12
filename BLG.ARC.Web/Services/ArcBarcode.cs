namespace BLG.ARC.Web.Services;
public static class ArcBarcode
{
    private const string Alphabet="0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%*";
    private static readonly int[] Encodings=[0x034,0x121,0x061,0x160,0x031,0x130,0x070,0x025,0x124,0x064,0x109,0x049,0x148,0x019,0x118,0x058,0x00d,0x10c,0x04c,0x01c,0x103,0x043,0x142,0x013,0x112,0x052,0x007,0x106,0x046,0x016,0x181,0x0c1,0x1c0,0x091,0x190,0x0d0,0x085,0x184,0x0c4,0x0a8,0x0a2,0x08a,0x02a,0x094];
    public sealed record Bar(int X,int Width);
    public static (int Width,IReadOnlyList<Bar> Bars)? Encode(string tracking){if(tracking.Length==0||tracking.Length>22||tracking.Any(c=>c=='*'||!Alphabet.Contains(c)))return null;var bars=new List<Bar>();int x=10;foreach(char ch in "*"+tracking+"*"){int pattern=Encodings[Alphabet.IndexOf(ch)];for(int i=0;i<9;i++){int w=(pattern&(1<<(8-i)))==0?1:3;if(i%2==0)bars.Add(new(x,w));x+=w;}x++;}return(x+9,bars);}
}
