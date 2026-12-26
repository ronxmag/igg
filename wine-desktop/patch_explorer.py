"""patch_explorer.py APP [--check|--undo] : GodsWar.app's Wine desktop process keeps normal priority.
explorer.exe /desktop in the Wine build we use (Sikarugir WS12WineCX24.0.7_7) first sets itself to IDLE_PRIORITY_CLASS and THREAD_PRIORITY_IDLE. macOS then runs that thread at
priority 0: on a busy Mac it gets no processor time at all, the Mac display driver is never loaded and the game has no desktop ("The explorer
process failed to start"). Two numbers per file change: 0x40 -> 0x20 (NORMAL_PRIORITY_CLASS) and -15 -> 0. Only the exact known files are touched."""
import hashlib, os, sys
D='/Contents/SharedSupport/wine/lib/wine/'
F={'x86_64-windows/explorer.exe':('ffeadd1f07819a9c49cce5a2bfdaa945537438fce306f5873a1527b7aa29b301',
     bytes.fromhex('ba400000004531f64889cd48c7c1ffffffffff157d590100baf1ffffff'),bytes.fromhex('ba200000004531f64889cd48c7c1ffffffffff157d590100ba00000000')),
   'i386-windows/explorer.exe':('c674386fba1e79e514a023d8765bc0bf57badff32396c83b5f83c4591fb49959',None,None)}
# 32 bit: movl $0x40,4(%esp) ... call SetPriorityClass, sub $8,%esp, movl $-15,4(%esp)
T=bytes.fromhex('83ec08c7442404f1ffffffc70424feffffffff1588c441000fb70b')
def one(p,sha,old,new,mode):
    b=open(p,'rb').read(); h=hashlib.sha256(b).hexdigest()
    if old is None:
        i=(b if h==sha else b.replace(T.replace(b'\xf1\xff\xff\xff',b'\0\0\0\0'),T)).find(T); assert i>0,'32 bit site'
        o=b if h==sha else None; k=i-40
        def swap(x,cl,pr):
            j=x.rfind(b'\xc7\x44\x24\x04'+(b'\x40' if cl==b'\x20' else b'\x20')+b'\0\0\0',k,i); assert j>0,'32 bit class site'
            x=bytearray(x); x[j+4:j+5]=cl; x[i+7:i+11]=pr; return bytes(x)
        fwd=lambda x:swap(x,b'\x20',b'\0\0\0\0'); back=lambda x:swap(x,b'\x40',b'\xf1\xff\xff\xff')
    else:
        fwd=lambda x:x.replace(old,new); back=lambda x:x.replace(new,old)
        assert (b.count(old),b.count(new)) in ((1,0),(0,1)),'64 bit site'
    if h==sha: st='stock'
    elif hashlib.sha256(back(b)).hexdigest()==sha: st='patched'
    else: raise SystemExit(p+': not the known file, left alone')
    if mode=='--check': print(p[p.index('lib/'):],st); return st=='patched'
    out={'':fwd,'--undo':back}[mode](b) if (st=='stock')==(mode=='') else b
    if out!=b:
        t=p+'.new'; open(t,'wb').write(out); os.chmod(t,os.stat(p).st_mode); os.replace(t,p)
    print(p[p.index('lib/'):],'patched' if mode=='' else 'stock',hashlib.sha256(out).hexdigest()[:12]); return True
a=sys.argv[1]; m=sys.argv[2] if len(sys.argv)>2 else ''
sys.exit(0 if all([one(a+D+n,*v,m) for n,v in F.items()]) else 1)
