#!/usr/bin/env python3
"""Materialize ONLY the offline atlas projection from a measured JSON; it never creates global telemetry."""
import argparse,hashlib,json,shutil
from pathlib import Path
p=argparse.ArgumentParser();p.add_argument('measurement',type=Path);p.add_argument('plates',type=Path);p.add_argument('atlas_root',type=Path);p.add_argument('--historical-sky',type=Path);a=p.parse_args()
j=json.loads(a.measurement.read_text());t=j['branches'][0]['tests'];b=j['branches'][0]
out=a.atlas_root/'lighting-v2/plates';out.mkdir(parents=True,exist_ok=True);data=a.atlas_root/'data';data.mkdir(exist_ok=True)
sha=lambda q:hashlib.sha256(q.read_bytes()).hexdigest()
fx={n:v for n,v in j['candidate_source_sha256'].items() if n.startswith('Shaders/')};fxkey=hashlib.sha256(json.dumps(fx,sort_keys=True).encode()).hexdigest()
pairs=[];stages=[]
def pair(title,A,B,l,r,context,metric):
    pairs.append(dict(title=title,a=A+'.png',b=B+'.png',left=l,right=r,context=context,metric=metric))
def dec(x,n=2):return f'{x:.{n}f}'.replace('.',',')
for typ,label in [('day','Полярный день'),('whiteout','Плотная облачность'),('twilight','Сумерки'),('night','Ночь')]:
    rr=next(x for x in t['sky_only']['measurements'] if x['regime']==typ)
    pair('Небо без снежинок · '+label,'sky-control','sky-'+typ,'Однородная контрольная плоскость','Только Sky + PresentSky',
      'Синтетический контроль безопасного фона и прочитанный Sky В2 при фиксированной камере. Осадков и объектов нет. Контроль не изображает вид старой игры.',
      'Среднее Y′, 8-битные коды: верх '+dec(rr['upper_Yprime_codes'])+' · горизонт '+dec(rr['horizon_Yprime_codes'])+' · |Δ| '+dec(abs(rr['upper_Yprime_codes']-rr['horizon_Yprime_codes']))+'.')
q=t['roof_7']['cases'];pair('№7 · Наклонная крыша','roof-native-only','roof-display','Только модель нативного ×2','Pre-LOS Display',
  'Один и тот же наклонный полигон и камера. В контроле карта света искусственно уменьшена, в варианте добавлен реальный V2 Direct. Происхождение архивного дефекта не установлено.',
  'Ошибка положения границы V2 (худший p95): '+dec(max(x['material_contour_error_p95_px'] for x in q),3)+' px; внутри за непрозрачной преградой внешняя мощность 0.')
hz=t['haze_12'];pair('№12 · Воздушный градиент','haze-off','haze-display','Плоскость без тумана','Medium → Reconstruct → Finish',
  'Оптика включена на заранее заданном плавном поле. Фазы сетки, порывы, сплошной металл и проём прогоняются отдельно. Нативный LOS отсутствует.',
  'Ширина 512 px · максимальный |Δα| между соседями '+dec(max(x['max_adjacent_alpha_full_512'] for x in hz['rows']),6)+'. В закрытом интерьере '+str(hz['sealed_interior_peak'])+'; в контрольном проёме α не ноль.')
for code,label in [('card-245','245 · светлая карта'),('card-64','64 · тёмная карта'),('archive-1','архивный кроп №1'),('archive-5','архивный кроп №5')]:
    r=next(x for x in t.get('flake_cards_only',t.get('flakes_1_5'))['cards'] if x['plate']==code and x['tick']==1)
    pair('Штатный кристалл · '+label,'flakes-'+code+'-off','flakes-'+code+'-on','Чистая подложка','Mode 1: геометрия V2, цвет V1',
      'Штатная настройка: исходная фотометрия, подтверждённое укрытие V2. Компилируются настоящие FlakeVS/FlakePS. Подложка и экспозиция не изменены. В архивном варианте это наложение тестовой частицы на исходные пиксели, не новая игровая съёмка.',
      'Пиковое покрытие '+dec(r['coverage_peak'],4)+' · '+str(r['fragment_area_px'])+' px с покрытием · в центре |ΔY′| '+dec(r['median_abs_delta_Yprime_centre_codes'])+' кода · изменение среднего вне силуэта '+dec(r['control_ROI_delta_mean_codes'])+'.')
pop=next(r for r in t['population_1_5_dark']['cases'] if r['tick']==97)
for n,label in [('archive-1','архивный кроп №1'),('archive-5','архивный кроп №5'),('night-control','ночной контроль')]:
    x=pop['cards'][n];name='p97-'+n
    pair('Популяция снега · '+label,name+'-v1',name+'-v2','V1: исходный режим','Штатный V2: mode 1',
       'Не игровая пара: в обеих половинах та же популяция WeatherParticles и идентичная подложка. Реальный C# отбирает и упаковывает частицы; настоящие FlakeVS/FlakePS рисуют их в отдельную цель. Штатный режим всегда сохраняет исходное альбедо снежинки и не читает RGB подложки. Архивные фоны не восстановлены из V2.',
       'Тик 97 · '+str(pop['actual_submitted'])+' отправлено, '+str(pop['after_projection_ids_visible'])+' ID с ненулевым покрытием; доля покрытых пикселей с |ΔY′| ≥ 2 кода: '+dec(100*x['legacy_fraction_abs_delta_ge2'],1)+'% → '+dec(100*x['new_fraction_abs_delta_ge2'],1)+'%. Медиана Y′ подложки '+dec(x['underlying_Yprime_p10_p50_p90'][1],1)+'; среднее |Δ| вне частиц '+dec(x['control_ROI_outside_particle_mean_abs_delta'],2)+'. Три тика проверены отдельно; '+j['population_gate']['status']+' относится только к стенду.')
    stages.append((name+'-off.png',label+' · исходный фон без тестовых снежинок'))
m=t['registered_sky_experiment']['rows'];bright=next(x for x in m if x['name']=='bright-clear-upper-config');night=next(x for x in m if x['name']=='default-night')
def frac(x):return dec(100*x,1)+'%'
def diff(key,row):return 'Доля покрытых пикселей с |ΔY′|≥2: '+frac(row[key][0])+' → '+frac(row[key][1])+'.'
pair('Только эксперимент · верх яркого неба','experiment-bright-private-sky-default','experiment-bright-private-sky-research','Штатный mode 1','Mode 2: opt-in + private Sky',
     'Настоящая связка Sky → PresentSky → FlakeVS/FlakePS в EGL; для этой пары нет постороннего объекта перед небом. Калибровка верхнего дневного режима 1,35. Эксперимент по умолчанию выключен.',
     'Доля покрытых пикселей с |ΔY′|≥2: '+frac(bright['V1_fraction_abs_Yprime_ge2'])+' → '+frac(bright['V2_fraction_abs_Yprime_ge2'])+'. Это не результат штатного режима на белой поверхности.')
for name,foreground,row,label in [('bright-clear-upper-config',64,bright,'тёмный предмет перед ярким небом'),('default-night',249,night,'белая поверхность перед тёмным небом')]:
    key='experiment-'+name+'-fg'+str(foreground)
    pair('Контрпример · '+label,key+'-default',key+'-research','Штатный mode 1','Опциональный mode 2',
         'Предмет заменён непрозрачной контрольной плоскостью на месте назначения. Алгоритму не подают её RGB: эксперименту доступно только отдельное private Sky. Поэтому небо не гарантирует видимость перед произвольным объектом.',
         diff('independent_foreground_'+str(foreground),row))
f=next(x for x in t['flake_cards_only']['cards'] if x['plate']=='card-245' and x['tick']==1)
pair('Идеальная белая карта · не штатный путь','flakes-card-245-on','flakes-card-245-m2-ideal','Штатный mode 1','Вручную подставлена точно та же карта в s2',
     'Фиксированная карта кода 245 и ровно одна упакованная частица. Подстановка карты вместо private Sky является контролем чувствительности шейдера, не режимом игры.',
     'Медиана |ΔY′| центра: '+dec(f['median_abs_delta_Yprime_centre_codes'])+' → '+dec(f['experiment_mode2_exact_injected_plate_median_delta_codes'])+' кода. Требование для штатного прохода ≥2 кода; итог '+j['default_optical_gate']['status']+'.')
r=t['diagonal_and_transport']['diagonal_slow_sweep']
pair('Медленный поворот · диагональный свет','diagonal-beam-0','diagonal-beam-18','Положение 0','Положение 18',
     'Не граница крыши: одиночный гражданский световой конус очень медленно поворачивается при неподвижной камере. Показаны относительные линейные значения, обрезанные для SDR одинаково для обоих изображений, не игровая яркость.',
     '19 положений: ошибка движения половинной мощности между соседними кадрами ≤ '+dec(r['max_error_in_interframe_motion_px'],4)+' px.')
pair('Пять источников · FP16','five-practicals-off','five-practicals-on','Нативная амплитуда 0','Пять источников ×10 + атмосфера + bloom',
     'Синтетические источники и снег, настоящие шейдерные проходы и форматы. Это не сравнение частоты кадров и не реальные фары конкретного меша.',
     'Пик DirectLight '+dec(max(q['direct_FP16_peak'] for q in t['photometry']['full_chain']))+' относительных единиц; clipping источника при нативном белом подсчитывается отдельно.')
pair('Bloom · непроницаемая стенка','bloom-off','bloom-on','β=0','Перераспределённый HDR-избыток',
     'Тот же импульс у препятствия и контрольный импульс в открытом домене. Слева от стены эффект остаётся видимым; справа сравниваются байты результата.',
     'Максимальная разница за стеной '+str(t['bloom']['sealed_across_wall_max_delta_code'])+' кода.')
for name,descr in [('roof-albedo','Сцена без света: синтетическая однородная поверхность'),('roof-native-coarse','Низкое разрешение нативной карты: стендовый аналог'),('roof-material','CabMask.R: полное покрытие крыши'),('roof-normal','NormalMaterial: RGB-данные (не альбедо)'),('roof-shadow','ShadowView: выбранный источник'),('roof-polar','Polar: 1 из 8 рядов (превью данных RGBA32F)'),('roof-direct','DirectLight: FP16, SDR-превью ограничено диапазоном 0…1'),('roof-air-zero-control','Fog: зарегистрированная нулевая контрольная оптика крыши'),('haze-ramp','FogFull.A: плавная дымка'),('haze-domain','FogFull.A: закрытый интерьер и открытый коридор')]:stages.append((name+'.png',descr))
for f in {n for q in pairs for n in (q['a'],q['b'])}|{n for n,_ in stages}:
 src=a.plates/f
 if j.get('artifact_png_sha256') and sha(src)!=j['artifact_png_sha256'][f]:raise ValueError('artifact mismatch '+f)
 shutil.copyfile(src,out/f)
# Historical independent replay by root, source pass versions; not a controlled comparison to V2.
history=[]
if a.historical_sky:
 from PIL import Image
 known={'storm-2ab4d97':(133,102),'storm-15949e4':(126,121),'clear-2ab4d97':(194,137),'clear-15949e4':(199,147)}
 for name,expected in known.items():
    src=a.historical_sky/(name+'.png')
    with Image.open(src) as im:
        if im.size!=(345,208):raise ValueError('historical sky raster dimensions')
        def middle(box):
            vals=sorted(im.crop(box).convert('L').tobytes());return vals[(len(vals)-1)//2]
        measured=middle((0,0,345,60)),middle((0,142,345,202))
        if measured!=expected:raise ValueError('historical sky benchmark differs: '+name)
    shutil.copyfile(src,out/src.name);history.append(dict(name=src.name,sha256=sha(src),upper_horizon_Pillow_L=measured,source_scope='separate translated historical HLSL run'))
 pair('История шейдера · плотная дымка','storm-2ab4d97','storm-15949e4','2ab4d97','15949e4','Отдельный прогон старого sky.fx с одними настройками на исходных VS + AtmospherePS/PS, DX-ветвь → EGL (не нативный DX). Не сравнивайте эти абсолютные числа с V2: метод и области другие.','Медианы верх ↔ горизонт (8-битный серый Pillow L): 133 ↔ 102, затем 126 ↔ 121.')
 pair('История шейдера · умеренная дымка','clear-2ab4d97','clear-15949e4','2ab4d97','15949e4','Тот же исторический стенд: плоский профиль плотной дымки не доказывает исчезновение градиента в любом состоянии.','Медианы верх ↔ горизонт (Pillow L): 194 ↔ 137, затем 199 ↔ 147.')
js=dict(renderer=b['context']['GL_RENDERER'],shader_set=fxkey,shader_sha256=fx,pairs=pairs,stages=stages,historical_root_replay=history,native_game_capture=None,default_optical_gate=j['default_optical_gate']['status'],aggregate_offline_gate=j['aggregate_offline_gate'],release='NO-GO')
(data/'lighting_v2_measured.js').write_text('/* Offline: measured scene fixtures, never retail game captures. */\nwindow.LightingV2Measured='+json.dumps(js,ensure_ascii=False,indent=2)+';\n')
