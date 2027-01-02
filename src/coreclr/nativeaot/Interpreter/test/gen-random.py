# Generates test/Plugin/Random.g.cs: random functions, which the test runs compiled and interpreted to compare the results.
import random, sys
R=random.Random(int(sys.argv[1]) if len(sys.argv)>1 else 1); COUNT=int(sys.argv[2]) if len(sys.argv)>2 else 150
LOW,HIGH=map(int,sys.argv[3].split('-')) if len(sys.argv)>3 else (4,9); OUT=sys.argv[4] if len(sys.argv)>4 else 'test/Plugin/Random.g.cs'
T=['int','long','double','float','byte','short','uint']
NUM={'int':['0','1','(-1)','7','(-13)','255','65536','int.MaxValue'],'long':['0L','1L','(-5L)','(1L<<40)','long.MinValue'],'double':['0.5','2.0','-1.25','4.0','1e10'],'float':['0.5f','3f','-2.25f'],'byte':['(byte)200','(byte)3'],'short':['(short)-300','(short)9'],'uint':['5u','4000000000u']}
class F:
    def __init__(s): s.v=[]; s.n=0; s.depth=0; s.loops=0
    def var(s,t,write=False):
        c=[n for n,x,w in s.v if x==t and (w or not write)]; return R.choice(c) if c else None
    def e(s,t,d=0):
        r=R.random()
        if d>3 or r<.28: return s.var(t) or R.choice(NUM[t])
        if r<.36: return R.choice(NUM[t])
        if r<.44:
            u=R.choice(T); return f"(({t})({s.e(u,d+1)}))" if not (u in('double','float') and t not in('double','float')) else s.e(t,d+1)
        if r<.54: return s.call(t,d)
        if r<.60: return f"({s.c(d+1)} ? {s.e(t,d+1)} : {s.e(t,d+1)})"
        if r<.70:
            return {'int':f"data[{s.e('int',d+1)} & 7]",'long':f"s.L",'double':'s.D','float':f"(float)s.D",'byte':'s.B','short':'box.S','uint':f"(uint)box.I"}[t]
        if r<.74 and t=='int' and s.var('int',True): return R.choice(["({0} = {1})","({0} += {1})","{0}++","++{0}","{0}--"]).format(s.var('int',True),s.e('int',d+1))
        a,b=s.e(t,d+1),s.e(t,d+1)
        if t in('double','float'): return f"({a} {R.choice('+-*/')} {b})"
        o=R.choice(['+','-','*','&','|','^','<<','>>','/','%','+','-'])
        if o in('<<','>>'): return f"({t})({a} {o} (int)({s.e('int',d+1)} & {R.choice([7,31,63])}))" if t!='int' else f"({a} {o} {R.choice(['3','1','('+s.e('int',d+1)+')'])})"
        if o in '/%': b=f"({b} | 1)" if R.random()<.8 and t in('int','long','uint') else R.choice(['3','7','16']) if t!='int' or R.random()<.8 else f"data[{s.e('int',d+1)} & 7]"
        x=f"({a} {o} {b})"
        return f"({t}){x}" if t in('byte','short','uint') else x
    def c(s,d=0):
        r=R.random()
        if r<.15 and d<3: return f"({s.c(d+1)} {R.choice(['&&','||'])} {s.c(d+1)})"
        if r<.2: return f"!{s.c(d+1)}" if d<3 else 'true'
        if r<.25: return "(box.Next != null)"
        t=R.choice(T); return f"({s.e(t,d+1)} {R.choice(['<','>','<=','>=','==','!='])} {s.e(t,d+1)})"
    def call(s,t,d):
        a=lambda x:s.e(x,d+1)
        return {'int':lambda:R.choice([f"Add({a('int')}, {a('int')})",f"Square({a('int')})",f"box.Get({a('int')})",f"s.Sum({a('int')})",f"shape.Area({a('int')})",f"Narrow({a('byte')}, {a('int')})",f"new RandomBox({a('int')}, {a('short')}).I",f"Twice({a('int')})"]),
         'long':lambda:R.choice([f"Mix({a('int')}, {a('long')})",f"Wide({a('int')})"]),'double':lambda:R.choice([f"Half({a('double')})",f"Scale({a('float')}, {a('double')})"]),
         'float':lambda:f"(float)Half({a('float')})",'byte':lambda:f"Low({a('int')})",'short':lambda:f"(short)Low({a('int')})",'uint':lambda:f"(uint)Square({a('int')})"}[t]()
    def st(s,o,ind):
        p='    '*ind; r=R.random()
        if r<.22:
            t=R.choice(T); n=f"v{s.n}"; s.n+=1; o.append(f"{p}{t} {n} = ({t})({s.e(t)});"); s.v.append((n,t,True)); return
        if r<.48:
            t=R.choice(T); n=s.var(t,True)
            if n: o.append(f"{p}{n} = ({t})({s.e(t)});"); return
        if r<.56: o.append(p+R.choice([lambda:f"data[{s.e('int',2)} & 7] = {s.e('int',1)};",lambda:f"s.L = {s.e('long',1)};",lambda:f"s.D = {s.e('double',1)};",lambda:f"s.B = {s.e('byte',1)};",lambda:f"box.I = {s.e('int',1)};",lambda:f"box.S = {s.e('short',1)};",lambda:f"box.Next = {R.choice(['null','box','new RandomBox(1, 2)'])};",lambda:f"Counter += {s.e('int',1)};",lambda:f"Total = {s.e('double',1)};",lambda:f"Last = {R.choice(['null','box'])};",lambda:f"s.Set({s.e('int',1)});",lambda:f"box.Put({s.e('int',1)});",lambda:"shape = shape.Next();"])()); return
        if s.depth<3:
            s.depth+=1; k=len(s.v)
            if r<.78:
                o.append(f"{p}if ({s.c()})\n{p}{{"); s.block(o,ind+1); del s.v[k:]; o.append(p+'}')
                if R.random()<.5: o.append(f"{p}else\n{p}{{"); s.block(o,ind+1); del s.v[k:]; o.append(p+'}')
            elif s.loops<2:
                s.loops+=1; i=f"i{s.n}"; s.n+=1
                o.append(p+R.choice([f"for (int {i} = 0; {i} < {R.choice(['9','data.Length','6'])}; {i}++)",f"for (int {i} = 10; {i} > {R.choice(['0','-2'])}; {i} -= {R.choice('12')})",f"for (int {i} = 1; {i} <= 20; {i} += {i})"])+f"\n{p}{{")
                s.v.append((i,'int',False)); s.block(o,ind+1)
                if R.random()<.3: o.append(f"{p}    if ({s.c()}) {R.choice(['break','continue'])};")
                del s.v[k:]; o.append(p+'}'); s.loops-=1
            else: o.append(f"{p}switch ({s.e('int')} & 3) {{ case 0: box.I++; break; case 1: data[1]--; break; case 2: s.L ^= 5; break; }}")
            s.depth-=1; return
        o.append(f"{p}data[0] ^= {s.e('int',1)};")
    def block(s,o,ind):
        for _ in range(R.randint(1,4)): s.st(o,ind)
o='''// Generated by gen-random.py.
#pragma warning disable
namespace Plugins
{
    public class RandomBox
    {
        public int I; public short S; public RandomBox Next;
        public RandomBox(int i, short s) { I = i; S = s; }
        public int Get(int x) => I + x;
        public void Put(int x) { I ^= x; }
    }
    public struct RandomStruct { public long L; public double D; public byte B; public int Sum(int x) => (int)L + x; public void Set(int x) { L += x; B = (byte)x; } }
    public abstract class RandomShape { public abstract int Area(int x); public abstract RandomShape Next(); }
    public class RandomA : RandomShape { public override int Area(int x) => x * 3; public override RandomShape Next() => new RandomB(); }
    public class RandomB : RandomShape { public int Y = 5; public override int Area(int x) => x + Y; public override RandomShape Next() => new RandomA(); }
    public static class RandomFunctions
    {
        public static int Counter; public static double Total; public static RandomBox Last;
        static int Add(int a, int b) => a + b;
        static int Square(int a) => a * a;
        static int Twice(int a) { int b = a + a; return b; }
        static int Narrow(byte a, int b) => a * 1000 + b;
        static long Mix(int a, long b) => a ^ b;
        static long Wide(int a) => a;
        static double Half(double a) => a / 2;
        static double Scale(float a, double b) => a * b;
        static byte Low(int a) => (byte)a;
        static long Bits(double d) => d != d ? 1 : System.BitConverter.DoubleToInt64Bits(d);
'''
for n in range(COUNT):
    f=F(); f.v=[('a','int',True),('b','int',True),('x','double',True),('l','long',True)]; b=[]
    for _ in range(R.randint(LOW,HIGH)): f.st(b,3)
    o+=f"        static long F{n}(int a, int b)\n        {{ unchecked {{\n            double x = b * 0.25; long l = (long)a << 20;\n            int[] data = {{ a, b, 1, 2, 3, 4, 5, 6 }}; RandomBox box = new RandomBox(a, (short)b); RandomStruct s = default; RandomShape shape = new RandomA();\n"
    o+='\n'.join(b)+"\n            long hash = a * 31L + b * 17L + l + Bits(x) + s.L * 3 + Bits(s.D) + s.B + box.I + box.S + Counter + Bits(Total) + (Last == null ? 1 : 2) + shape.Area(3);\n            foreach (int d in data) hash = hash * 31 + d;\n            return hash;\n        } }\n"
o+='''
        public static long Run(int n, int a, int b)
        {
            Counter = 0; Total = 0; Last = null;
            try
            {
                switch (n)
                {
'''+''.join(f"                    case {n}: return F{n}(a, b);\n" for n in range(COUNT))+'''                }
            }
            catch (System.DivideByZeroException) { return Counter; }
            catch (System.OverflowException) { return Counter + 1; }
            return -123456789;
        }
        public const int Count = '''+str(COUNT)+''';
    }
}
'''
open(OUT,'w',newline='\n').write(o)
