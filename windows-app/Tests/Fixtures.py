"""Run inside a new empty test folder with ffmpeg on PATH."""
from pathlib import Path
import random, wave, math, struct, subprocess
random.seed(22)
def stamp(s,ass=False):
    z=round(s*1000)
    return f"{z//3600000:02}:{z//60000%60:02}:{z//1000%60:02}"+(f".{z%1000//10:02}" if ass else f",{z%1000:03}")
def srt(name,cues):
    Path(name+'.srt').write_text(''.join(f'{i+1}\n{stamp(a)} --> {stamp(b)}\nهذا اختبار للتوقيت رقم {i+1}\n\n' for i,(a,b) in enumerate(cues)),encoding='utf8')
t=10
cues=[]
for i in range(90):
    e=t+random.randint(10,35)/10
    cues.append((t,e))
    t=e+random.randint(4,37)/10
    if i==36: t+=95
srt('ref',cues)
srt('delay',[(a-3.25,b-3.25) for a,b in cues])
srt('late',[(a+1.55,b+1.55) for a,b in cues])
srt('jump',[(a-2-(90 if i>36 else 0),b-2-(90 if i>36 else 0)) for i,(a,b) in enumerate(cues)])
srt('drift',[(a*24/25,b*24/25) for a,b in cues])
srt('wrong',[(i*5+1,i*5+3) for i in range(87)])
srt('short',cues[:4])
srt('bounds',[(0,1)]+[(a+3,b+3) for a,b in cues])
Path('bad.srt').write_text('1\n00:00:00,000 --> ERROR\ninvalid\n')
Path('arabic.ass').write_text('[Script Info]\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n'+''.join('Dialogue: 0,'+stamp(a-1.5,True)+','+stamp(b-1.5,True)+r',Default,,0,0,0,,{\i1}تجربة عربية، مرحبا\Nسطر جديد'+'\n' for a,b in cues),encoding='utf-8-sig')
tone=b''.join(struct.pack('<h',int(17000*math.sin(i*math.pi/8))) for i in range(800))
with wave.open('sound.wav','wb') as f:
    f.setparams((1,2,8000,0,'NONE','NONE'))
    at=0
    for a,b in cues:
        f.writeframes(bytes(round(a*8000-at)*2))
        f.writeframes(tone*round((b-a)*10))
        at=round(b*8000)
    f.writeframes(bytes(20*16000))
for name in ['movie','audio']:
    cmd=['ffmpeg','-v','error','-f','lavfi','-i',f'color=black:s=160x90:r=1:d={math.ceil(t)+20}','-i','sound.wav']
    if name=='movie':cmd+=['-i','ref.srt','-c:s','srt','-metadata:s:s:0','language=eng']
    subprocess.run(cmd+['-c:v','libx264','-c:a','flac',name+'.mkv'],check=True)

srt('multiple',[(a+6*(i//30),b+6*(i//30)) for i,(a,b) in enumerate(cues)])
