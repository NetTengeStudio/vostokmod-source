(function () {
  'use strict';
  const ns = window.VostokModules || (window.VostokModules = {});
  const active = new WeakMap();
  const DT = 1 / 60, G = 9.81, R = .596, TAU = 2 * Math.PI, RAD = Math.PI / 180;
  const REST = .52, TRAVEL = .80, BUMP = .17, HZ = 1.55, SAG = G / (TAU * HZ) ** 2;
  const WHEEL = [-2.60, 1.10, 2.45], M0 = 9600, I0 = 48000, EQ = 240;
  const WHEEL_Y = R - 1.45, LINE_WHEEL_Y = WHEEL_Y + REST - SAG;
  const COLORS = ['#76dcfa', '#f4c57c', '#ec9bbf'];
  const clamp = (x, a, b) => Math.min(b, Math.max(a, x));
  const cross = (x, y, a, b) => x * b - y * a;
  const fmt = (val, digits = 2) => Number.isFinite(val)
    ? val.toLocaleString('ru-RU', {minimumFractionDigits: digits, maximumFractionDigits: digits}) : 'н/д';
  const precise = val => !Number.isFinite(val) ? 'н/д' : val === 0 ? '0'
    : Math.abs(val) < .001 ? val.toExponential(3).replace('.', ',').replace('-', '−') : fmt(val, 5);
  const esc = t => String(t).replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[c]);
  const presets = {
    flat: { title: 'Плоская дорога', text: 'Нажимайте газ и тормоз. Смотрите, как торможение переносит нагрузку на передний мост.', grade: 0, mu: .78 },
    slope: { title: 'Крутой склон', text: 'Уклон 16,7°. Положительный газ едет влево, вверх. Нажмите тормоз, затем дайте газ и посмотрите на откат.', grade: -16.7, mu: .78 },
    ice: { title: 'Неровный лёд', text: 'Низкое сцепление µ = 0,18. Даже при вращении колёс тяга ограничена нормальной нагрузкой.', grade: 0, mu: .18, rough: true },
    drop: { title: 'Тест падения', text: 'Кузов отпущен на 0,9 м выше положения покоя. Без контакта опора и тяга равны нулю; после приземления видны демпфирование и ход.', grade: 0, mu: .76, drop: .9 },
    deck: { title: 'Подвижная палуба', text: 'Три оси опираются на одну подвижную плиту: внедиагональные связи видны при газе и торможении. В JS плита имеет учебную вертикальную опору и угловой демпфер; на стенде Farseer плита свободная.', grade: 0, mu: .70, deck: true }
  };
  const labels = {
    flat_settle: 'Покой на плоскости', payload_settle: 'Груз +5,4 т', drop: 'Падение и затухание', bump: 'Наезд на неровность',
    gas_brake: 'Разгон и торможение', command_reverse: 'Смена направления', grade_hold: 'Удержание уклона',
    free_deck: 'Свободная динамическая палуба', grade_climb: 'Старт на подъёме'
  };

  function sectionMarkup() {
    return `
    <style>
    .vttr{color:#e6eef7;line-height:1.55;--vt-weak:#b1bfce;--vt-line:#304358;--vt-panel:#101b28;--vt-accent:#76dcfa;max-width:100%;min-width:0}
    .vttr,.vttr *{box-sizing:border-box}
    .vttr h2,.vttr h3,.vttr h4,.vttr p{margin:0}
    .vttr .vt-kicker{color:#8eddf0;letter-spacing:.13em;text-transform:uppercase;font:700 .77rem/1.3 system-ui,sans-serif}
    .vttr .vt-hero{padding:clamp(16px,3vw,30px);border:1px solid #34506a;border-radius:20px;margin:0 0 16px;
      background:radial-gradient(ellipse at 87% 12%,#1d3e51 0,transparent 58%),linear-gradient(125deg,#142433,#121c29 72%)}
    .vttr h2{margin:.3rem 0 .4rem;color:#f5fbff;font-size:clamp(1.65rem,4vw,2.7rem);line-height:1.1}
    .vttr h3{margin-bottom:5px;color:#eff8ff;font-size:1.25rem}
    .vttr h4{color:#eef8ff;font-size:1rem}
    .vttr .vt-hero p{max-width:76ch;color:var(--vt-weak);font-size:.94rem}
    .vttr .vt-pills{display:flex;flex-wrap:wrap;gap:6px;margin-top:12px}
    .vttr .vt-pill{font:650 .75rem system-ui,sans-serif;padding:4px 9px;border-radius:24px;border:1px solid #38526a;background:#132331;color:#c6eff6;white-space:nowrap}
    .vttr .vt-pill.is-warm{background:#2b241f;border-color:#594737;color:#ffd095}
    .vttr .vt-card{min-width:0;padding:14px;border:1px solid var(--vt-line);border-radius:16px;background:var(--vt-panel)}
    .vttr .vt-controls{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,165px),1fr));gap:10px 14px;align-items:end}
    .vttr .vt-controls label,.vttr .vt-log-header label{display:grid;gap:4px;min-width:0;font:650 .85rem/1.3 system-ui,sans-serif;color:#d9e7f2}
    .vttr .vt-range-label{display:flex;justify-content:space-between}
    .vttr :is(button,select){color:#eaf4fe;border:1px solid #3c5269;background:#152536;border-radius:8px;
      min-height:37px;max-width:100%;font:600 .85rem system-ui,sans-serif;padding:6px 9px}
    .vttr select{width:100%;color-scheme:dark}
    .vttr button{cursor:pointer;white-space:nowrap}
    .vttr button:hover,.vttr button[aria-pressed=true]{background:#214354;border-color:#668da8}
    .vttr :is(button,select,input):focus-visible{outline:2px solid #8cdfef;outline-offset:3px}
    .vttr :is(input[type=checkbox],input[type=range]){accent-color:#76dcfa;margin:0}
    .vttr input[type=range]{width:100%;height:25px}
    .vttr .vt-actions,.vttr .vt-flags,.vttr .vt-legend{display:flex;gap:8px 13px;flex-wrap:wrap;align-items:center;margin-top:9px}
    .vttr .vt-flags label{display:flex;align-items:center;gap:6px;font-size:.81rem;color:#d0deeb}
    .vttr .vt-actions{justify-content:space-between}
    .vttr .vt-actions div{display:flex;gap:6px;flex-wrap:wrap}
    .vttr .vt-quiet{font-size:.8rem;color:var(--vt-weak)}
    .vttr .vt-help{margin-top:9px;font-size:.85rem;color:#c3d3e2}
    .vttr .vt-scene-grid{display:grid;gap:12px;margin:12px 0;grid-template-columns:repeat(auto-fit,minmax(min(100%,360px),1fr))}
    .vttr [hidden]{display:none!important}
    .vttr .vt-scene{padding:0;overflow:hidden}
    .vttr .vt-scene-head{padding:10px 12px;display:flex;gap:8px;align-items:center;justify-content:space-between;flex-wrap:wrap;background:#132132}
    .vttr .vt-scene-head .vt-rev{color:var(--vt-weak);font:.75rem ui-monospace,monospace}
    .vttr canvas{display:block;width:100%;max-width:100%;background:#0d1826}
    .vttr canvas[data-vttr-scene]{height:clamp(225px,25vw,370px)}
    .vttr canvas[data-vttr-plot]{height:192px;border-radius:8px;margin:7px 0 3px}
    .vttr .vt-state{display:flex;gap:5px 12px;justify-content:space-between;flex-wrap:wrap;padding:6px 12px;
      font:600 .8rem/1.4 ui-monospace,monospace;color:#d5ecf4;background:#132132}
    .vttr .vt-table{width:100%;border-collapse:collapse;line-height:1.35;font-size:.79rem}
    .vttr .vt-table th,.vttr .vt-table td{padding:5px 8px;text-align:right;border-top:1px solid #273c50;font-variant-numeric:tabular-nums}
    .vttr .vt-table th:first-child,.vttr .vt-table td:first-child{text-align:left}
    .vttr .vt-table th{color:#b6cadd;font-weight:600}
    .vttr .vt-table td{color:#e7f1f8}
    .vttr .vt-legend span,.vttr .vt-chart-legend span{display:inline-flex;align-items:center;gap:5px;font:550 .77rem system-ui,sans-serif;color:#c2d2e0}
    .vttr .vt-dot{min-width:9px;height:9px;border-radius:20px;display:inline-block;background:var(--dot)}
    .vttr .vt-explain{margin:14px 0}
    .vttr .vt-explain summary{cursor:pointer;color:#a8e8f4;font-weight:700;font-size:.9rem}
    .vttr .vt-blocks{display:grid;gap:10px;margin-top:12px;grid-template-columns:repeat(auto-fit,minmax(min(100%,245px),1fr))}
    .vttr .vt-blocks article{background:#152332;border:1px solid #314459;border-radius:10px;padding:12px;color:#c1d0dd;font-size:.85rem}
    .vttr .vt-blocks h4{margin-bottom:4px}
    .vttr .vt-math{padding:5px 7px;margin:6px 0!important;overflow-wrap:anywhere;border-radius:5px;background:#0d1826;color:#e3f5ff;font:600 .78rem/1.45 ui-monospace,monospace}
    .vttr .vt-log-header{display:flex;gap:12px;justify-content:space-between;align-items:flex-end;flex-wrap:wrap}
    .vttr .vt-log-header label{min-width:min(100%,240px)}
    .vttr .vt-charts{display:grid;gap:12px;margin-top:10px;grid-template-columns:repeat(auto-fit,minmax(min(100%,max(328px,47%)),1fr))}
    .vttr .vt-source,.vttr .vt-unavailable{font-size:.83rem;color:#bdcddc;margin-top:9px;border-left:3px solid #5798ad;padding:6px 9px;background:#152436}
    .vttr .vt-unavailable{border-color:#e4b578;color:#f6cb90}
    .vttr .vt-chart-legend{display:flex;gap:6px 12px;flex-wrap:wrap}
    .vttr .vt-metrics{display:flex;gap:6px;margin-top:10px;flex-wrap:wrap}
    .vttr .vt-metrics span{padding:3px 8px;border:1px solid #324a62;border-radius:8px;background:#132231;font:600 .78rem/1.5 system-ui,sans-serif;color:#c8dde9}
    .vttr .vt-oracle{margin-top:12px}
    .vttr .vt-oracle article{display:grid;grid-template-columns:minmax(0,1.3fr) minmax(0,1fr) auto;gap:7px;align-items:center;font-size:.8rem;margin:5px 0;color:#d9e7ed}
    .vttr .vt-oracle article i{background:#0a1520;height:6px;border-radius:6px;overflow:hidden}
    .vttr .vt-oracle article i b{height:100%;display:block;border-radius:5px}
    .vttr .vt-oracle strong{font:700 .78rem ui-monospace,monospace;font-variant-numeric:tabular-nums}
    .vttr .vt-file-list{margin:7px 0 0;padding-left:1.25rem;overflow-wrap:anywhere;color:#b8cddd}
    .vttr .vt-file-list code{color:#d9e7f3}
    @media(max-width:420px){.vttr .vt-card{padding:10px}.vttr .vt-scene{padding:0}.vttr .vt-table :is(td,th){padding:4px}
      .vttr .vt-oracle article{grid-template-columns:minmax(0,1fr) auto}.vttr .vt-oracle article i{display:none}}
    </style>
    <div class="vt-hero">
      <div class="vt-kicker">04 / Контакт, импульс, камера</div>
      <h2>Физика К‑4310</h2>
      <p>Проверьте, как три оси делят нагрузку, как торможение меняет тангаж и почему плита под колёсами должна реагировать на все три оси. Схема в браузере и измерения Farseer разведены.</p>
      <div class="vt-pills"><span class="vt-pill is-warm">Интерактивная иллюстрация · JS</span><span class="vt-pill">Три оси · 1/60 с</span><span class="vt-pill">м / с / Н / Н·м</span><span class="vt-pill">Стенд Farseer отдельно</span></div>
    </div>
    <div class="vt-card">
      <div class="vt-controls">
        <label><span>Покрытие и сценарий</span><select data-vttr-control="terrain">${Object.entries(presets).map(([v,p])=>'<option value="'+v+'">'+p.title+'</option>').join('')}</select></label>
        <label><span class="vt-range-label">Газ / реверс <output data-vttr-value="throttle">0%</output></span><input data-vttr-control="throttle" type="range" min="-100" max="100" step="1" value="0" aria-label="Газ / реверс"></label>
        <label><span class="vt-range-label">Тормоз <output data-vttr-value="brake">0%</output></span><input data-vttr-control="brake" type="range" min="0" max="100" step="1" value="0"></label>
        <label><span>Режим сравнения</span><select data-vttr-control="compare"><option value="split">Было / Стало рядом</option><option value="overlay">Наложение контуров</option><option value="after">Только «Стало»</option></select></label>
      </div>
      <div class="vt-flags"><label><input data-vttr-control="forces" type="checkbox" checked> Силы и центр масс</label><label><input data-vttr-control="camera" type="checkbox" checked> Упреждение камеры</label><label><input data-vttr-control="payload" type="checkbox"> Груз +5,4 т</label></div>
      <div class="vt-actions"><div><button type="button" data-vttr-control="play" aria-pressed="true">Пауза</button><button type="button" data-vttr-control="step">Шаг 1/60 с</button><button type="button" data-vttr-control="reset">Сброс</button></div><span class="vt-quiet" data-vttr-time>Шаг 0 · 0,00 с</span></div>
      <p class="vt-help" data-vttr-hint></p>
    </div>
    <div class="vt-scene-grid">
      <article class="vt-card vt-scene" data-vttr-panel="before">
        <div class="vt-scene-head"><h4>Было · только диагональ опоры</h4><span class="vt-rev" data-vttr-rev="before"></span></div>
        <canvas data-vttr-scene="before" role="img" aria-label="Схема До: грузовик, три оси, силы, центр масс">Для схемы нужен Canvas 2D.</canvas>
        <div class="vt-state" data-vttr-state="before"></div>
        <table class="vt-table" aria-label="Расчёт JS: до"><thead><tr><th>Мост</th><th>Опора, кН</th><th>Тяга, кН</th><th>Ход, см</th><th>Скольж., %</th></tr></thead><tbody data-vttr-axles="before"></tbody></table>
      </article>
      <article class="vt-card vt-scene" data-vttr-panel="after">
        <div class="vt-scene-head"><h4>Стало · связь всех осей</h4><span class="vt-rev" data-vttr-rev="after"></span></div>
        <canvas data-vttr-scene="after" role="img" aria-label="Схема После: физические силы, ход ступиц и область упреждения камеры">Для схемы нужен Canvas 2D.</canvas>
        <div class="vt-state" data-vttr-state="after"></div>
        <table class="vt-table" aria-label="Расчёт JS: после"><thead><tr><th>Мост</th><th>Опора, кН</th><th>Тяга, кН</th><th>Ход, см</th><th>Скольж., %</th></tr></thead><tbody data-vttr-axles="after"></tbody></table>
      </article>
    </div>
    <div class="vt-legend">
      <span><i class="vt-dot" style="--dot:#78e1dd"></i> Нормальная сила</span><span><i class="vt-dot" style="--dot:#ed8bb7"></i> Тяга / торможение</span>
      <span><i class="vt-dot" style="--dot:#f4c57c"></i> Скорость скольжения</span><span><i class="vt-dot" style="--dot:#f6d17b"></i> Центр масс</span>
      <span><i class="vt-dot" style="--dot:#b5ed9b"></i> Упреждение и его отдельная рамка</span>
    </div>

    <details class="vt-card vt-explain">
      <summary>Как читать модель: что перенесено из C#, а что упрощено</summary>
      <div class="vt-blocks">
        <article><h4>Обе версии: Farseer и подвеска</h4>В <code>main</code> уже были одна рама, три sweep-запроса, связанные нормальные реакции, балансир, упоры и ограничение тяги. Слева не «езда по скрипту». После 15949e4 ход ступицы хранится со знаком, включая разгруженный мост.
          <p class="vt-math">F = clamp((E·s − (c + k·dt)·v) / (s² + (c + k·dt)·dt·Aᵢᵢ), 0, Fₘₐₓ)</p>
          (s) — проекция оси стойки на нормаль. При (F=0) шина не создаёт тягу. В JS перенесена сухая ветка пружины; снег, вода, реальная коллизия корпуса и 2,5D-поворот не моделируются.</article>
        <article><h4>Что меняется на общей плите</h4>Раньше скорость опоры в касательной строке менял только её собственный импульс (SᵢᵢJᵢ). Теперь участвуют соседние оси и уже вычисленные нормальные импульсы.
          <p class="vt-math">Sᵢⱼ = (tᵢ·tⱼ)/mₛ + (rᵢ×tᵢ)(rⱼ×tⱼ)/Iₛ</p>
          Для разных тел или неподвижной опоры перекрёстная поправка равна нулю. Слева также воспроизведён старый сброс передачи при откате, справа удерживается уже выбранная передача. Сам по себе разрыв скоростей на схеме не измеряет вклад формулы Sᵢⱼ. Настоящие силы прикладываются попарно один раз до нативного <code>World.Step</code>. В JS трение спроецировано на одну касательную, коробка и тяговая эластика упрощены.</article>
        <article><h4>Ступица, сеть и камера</h4>Видимый ход локального моста рассчитан по знаку. Из старых 3×8 бит нельзя восстановить отрицательный ход: это ограниченная оценка, а не новый сетевой формат.
          <p class="vt-math">H = A − up·(L₀ − ход); цель упреждения = clamp((0,46vₓ, 0,25vᵧ), ±границы)</p>
          Рамка показывает допуск упреждения, а не весь экран. Камера добавляет его только к движению камеры, не к координатам рамы. Нет крена как физической оси в 2D.</article>
        <article><h4>Граница визуальной приёмки</h4>Силуэт, размеры деталей и трассы на канвасе схематичны. Нет оригинального <code>C4310.xml</code>, <code>.bovmesh</code> и игровой карты: pivot/LOD, вода, SP/MP и финальный кадр не проверены. Моторный/шинный эффект в игре реагирует на топливо, нагрузку и работу контакта, а не на нажатие клавиши.</article>
      </div>
      <ul class="vt-file-list" data-vttr-files></ul>
    </details>

    <div class="vt-card">
      <div class="vt-log-header"><div><div class="vt-kicker">Стенд / измеренная телеметрия</div><h3>Что зарегистрировал Farseer</h3></div>
        <label>Сценарий записи<select data-vttr-control="recording"></select></label></div>
      <div class="vt-source" data-vttr-source></div>
      <div class="vt-metrics" data-vttr-metrics></div>
      <div class="vt-charts" data-vttr-charts>
        <article><h4>Тангаж после шага</h4><canvas data-vttr-plot="pitch" role="img" aria-label="Записанный тангаж относительно уклона в градусах"></canvas><div class="vt-chart-legend" data-vttr-legend="pitch"></div></article>
        <article><h4>Знаковый ход подвески</h4><canvas data-vttr-plot="travel" role="img" aria-label="Записанный ход трёх мостов в сантиметрах"></canvas><div class="vt-chart-legend" data-vttr-legend="travel"></div></article>
        <article><h4>Момент двигателя и сцепления</h4><canvas data-vttr-plot="torque" role="img" aria-label="Записанные моменты двигателя и сцепления в ньютон-метрах"></canvas><div class="vt-chart-legend" data-vttr-legend="torque"></div></article>
        <article><h4>Скольжение трёх мостов</h4><canvas data-vttr-plot="slip" role="img" aria-label="Записанный коэффициент проскальзывания по мостам в процентах"></canvas><div class="vt-chart-legend" data-vttr-legend="slip"></div></article>
      </div>
      <div class="vt-oracle" data-vttr-oracle></div>
      <p class="vt-help" data-vttr-notes></p>
    </div>`;
  }

  function makeState(p, payload) {
    const m = M0 + payload, cx = 1.7 * payload / m, cy = .75 * payload / m;
    const theta = p.grade * RAD, c = Math.cos(theta), s = Math.sin(theta);
    const y = 1.45 + (p.drop || 0), x0 = 0;
    return {
      m, cx, cy, I: I0 + payload * (1.7 ** 2 + .75 ** 2) - m * (cx * cx + cy * cy),
      x:x0 + c*cx - s*(cy+y), y:s*cx + c*(cy+y), a:theta, vx:0, vy:0, w:0,
      rocker:0, rockerRate:0, clutch:0, rpm:800, gear:0, appliedTorque:0, tick:0,
      contacts: WHEEL.map(() => ({length:0,free:0,stroke:0,rim:0,phase:0,load:0,impulse:0,slip:0})),
      deck:p.deck ? {x:0,y:-1.55,a:0,vx:2.4,vy:0,w:.11,m:12500,I:160000} : null,
      cam:{x:0,y:0,rx:0,ry:0,bx:0,by:0,ready:false}, error:0
    };
  }
  function bodyPt(b, x, y) {
    const c = Math.cos(b.a), s = Math.sin(b.a), u = x-b.cx, v = y-b.cy;
    return {x:b.x + c*u - s*v, y:b.y + s*u + c*v};
  }
  const iceY = x => .17 * Math.sin(1.70*x+.80) + .061 * Math.sin(4.5*x-1.10);
  const stepX = .39;
  function ground(b,p,x) {
    if (b.deck) return b.deck.y + (x-b.deck.x)*Math.tan(b.deck.a) + 1.55 / Math.cos(b.deck.a);
    if (!p.rough) return x*Math.tan(p.grade*RAD);
    const i = Math.floor(x/stepX), x0 = i*stepX, y0 = iceY(x0);
    return y0 + (iceY(x0+stepX)-y0)*((x-x0)/stepX);
  }

  // Swept dry strut. For an ice segment the projection is checked against the
  // segment, and vertices get an independent circle/line first-hit test.
  function cast(b, p, a, ux, uy, reach) {
    let h = null, max = reach;
    function segment(x0,y0,x1,y1) {
      const dx=x1-x0, dy=y1-y0, length=Math.hypot(dx,dy), nx=-dy/length, ny=dx/length;
      const s=nx*ux+ny*uy;
      if (!(s>.2)) return;
      const l=((a.x-x0)*nx+(a.y-y0)*ny-R)/s;
      if (l < -R || l > max) return;
      const x=a.x-ux*l-R*nx, y=a.y-uy*l-R*ny;
      const along=((x-x0)*dx+(y-y0)*dy)/length;
      if (along < -1e-8 || along > length+1e-8) return;
      h={x,y,nx,ny,l,s}; max=l;
    }
    function vertex(x,y) {
      const dx=a.x-x, dy=a.y-y, d=dx*ux+dy*uy, inside=R*R-dx*dx-dy*dy+d*d;
      if (inside < 0) return;
      const l=d-Math.sqrt(inside);
      if (l < -R || l > max) return;
      const nx=(dx-l*ux)/R, ny=(dy-l*uy)/R, s=nx*ux+ny*uy;
      if (!(s>.2)) return;
      h={x,y,nx,ny,l,s}; max=l;
    }
    if (!p.rough) {
      segment(a.x-4,ground(b,p,a.x-4),a.x+4,ground(b,p,a.x+4)); return h;
    }
    const j0 = Math.floor((a.x-(reach+R))/stepX), j1 = Math.ceil((a.x+(reach+R))/stepX);
    for(let j=j0;j<j1;j++){
      const left=j*stepX, right=(j+1)*stepX, y=iceY(left);
      segment(left,y,right,iceY(right));
      vertex(left,y);
    }
    return h;
  }
  function share(cx,i) {
    const rear = .5*(WHEEL[1]+WHEEL[2]), front = clamp((rear-cx)/(rear-WHEEL[0]),0,1);
    return i===0 ? front : .5*(1-front);
  }
  function spring(c,v,inv) {
    if (!(c.s > .2 && c.l <= c.maxTravel && c.l <= c.rest)) return 0;
    let k=c.k, e=k*(c.rest-c.l);
    if(c.l<c.stop){ e+=3.5*k*(c.stop-c.l); k*=4.5; }
    const damping=v*c.s + inv*DT*e<0 ? c.compDamper : c.rebDamper;
    const z=damping+DT*k, d=c.s*c.s+z*DT*inv;
    return clamp((e*c.s-z*v)/d,0,c.maxLoad);
  }
  function cameraStep(b) {
    // Default schematic viewport is 20 × 10 m at zero roll. The two
    // allowances (18% and 12%) contain the 3.2 × 1.05 m world-axis half-box.
    const c=b.cam; c.bx=3.2; c.by=1.05;
    if(!c.ready){c.ready=true; return;}
    const omega=6.4, decay=Math.exp(-omega*DT);
    const advance=(x,v,target,bound)=>{
      const displacement=x-target, joint=v+omega*displacement;
      const y=target+(displacement+DT*joint)*decay, bounded=clamp(y,-bound,bound);
      return [bounded,y===bounded?(v-omega*DT*joint)*decay:0];
    };
    [c.x,c.rx]=advance(c.x,c.rx,clamp(.46*b.vx,-c.bx,c.bx),c.bx);
    [c.y,c.ry]=advance(c.y,c.ry,clamp(.25*b.vy,-c.by,c.by),c.by);
  }

  function advance(b, p, throttle, brake, revised) {
    const ux=-Math.sin(b.a), uy=Math.cos(b.a), deck=b.deck, rows=b.contacts;
    const ax0=b.vx, ay0=b.vy-G*DT, aw0=b.w;
    // The stabilizer keeps the illustrated deck in shot. The separate
    // recorded free-deck test has no such springs.
    const dsx=deck?deck.vx:0, dsy=deck?deck.vy-DT*(18*(deck.y+1.55)+4*deck.vy):0;
    const dsw=deck?deck.w-DT*(6*deck.a+3*deck.w):0;
    const N=Array.from({length:3},()=>[0,0,0]);
    const T=Array.from({length:3},()=>[0,0,0]);
    for(let i=0;i<3;i++){
      const c=rows[i], sign=i===1?1:i===2?-1:0;
      c.anchor=bodyPt(b,WHEEL[i],LINE_WHEEL_Y);
      const h=cast(b,p,c.anchor,ux,uy,TRAVEL+Math.abs(sign)*(TRAVEL-REST));
      c.load=c.impulse=c.slip=c.slipSpeed=0; c.hit=!!h; c.s=0;
      c.free=-sign*b.rocker; c.stroke=c.free; c.brakeImpulse=0;
      if(!h)continue;
      c.x=h.x; c.y=h.y; c.nx=h.nx; c.ny=h.ny; c.l=h.l; c.s=h.s;
      c.tx=-h.ny; c.ty=h.nx;
      c.rx=h.x-b.x; c.ry=h.y-b.y;
      c.dx=deck?h.x-deck.x:0; c.dy=deck?h.y-deck.y:0;
      c.nArm=cross(c.rx,c.ry,c.nx,c.ny); c.tArm=cross(c.rx,c.ry,c.tx,c.ty);
      c.dnArm=cross(c.dx,c.dy,c.nx,c.ny); c.dtArm=cross(c.dx,c.dy,c.tx,c.ty);
      const empty=M0*share(0,i), loaded=b.m*share(b.cx,i);
      c.k=empty*(TAU*HZ)**2;
      const critical=2*Math.sqrt(c.k*loaded);
      c.compDamper=.60*critical;c.rebDamper=.78*critical;
      c.rest=REST-c.free; c.stop=BUMP-c.free; c.maxTravel=TRAVEL+Math.abs(sign)*(TRAVEL-REST);
      c.maxLoad=4*G*Math.max(empty,loaded);
      c.freeV=(ax0-dsx)*c.nx+(ay0-dsy)*c.ny+aw0*c.nArm-dsw*c.dnArm-sign*b.rockerRate*c.s;
    }
    for(let i=0;i<3;i++) {
      const c=rows[i]; if(!c.hit)continue;
      for(let j=0;j<3;j++){
        const d=rows[j]; if(!d.hit)continue;
        N[i][j]=(c.nx*d.nx+c.ny*d.ny)/b.m+c.nArm*d.nArm/b.I+
          (deck?(c.nx*d.nx+c.ny*d.ny)/deck.m+c.dnArm*d.dnArm/deck.I:0);
        T[i][j]=deck?(c.tx*d.tx+c.ty*d.ty)/deck.m+c.dtArm*d.dtArm/deck.I:0;
      }
    }
    for(let pass=0;pass<8;pass++){
      let delta=0;
      for(let k=0;k<3;k++){
        const i=(pass&1)?2-k:k, c=rows[i]; if(!c.hit)continue;
        let free=c.freeV;
        for(let j=0;j<3;j++)if(j!==i)free+=N[i][j]*rows[j].load*DT;
        const f=spring(c,free,N[i][i]); delta=Math.max(delta,Math.abs(f-c.load)); c.load=f;
      }
      if(delta<.1)break;
    }
    const beam=2*EQ, damping=(rows[1].hit?rows[1].compDamper:0)+(rows[2].hit?rows[2].compDamper:0);
    b.rockerRate=(b.rockerRate+(rows[2].load*rows[2].s-rows[1].load*rows[1].s)*DT/beam)/(1+damping*DT/beam);
    const rocker=b.rocker+b.rockerRate*DT;
    b.rocker=clamp(rocker,-(TRAVEL-REST),TRAVEL-REST);
    if(rocker!==b.rocker)b.rockerRate=0;

    // Apply normal reactions to trial speeds first, exactly as the production
    // split solves support before the driveline. Impulses have units N·s.
    let vx=ax0, vy=ay0, w=aw0, deckVx=dsx, deckVy=dsy, deckW=dsw;
    for(const c of rows){
      if(!(c.load>0))continue;
      c.stroke=REST-c.l;
      const j=c.load*DT;
      vx+=c.nx*j/b.m;vy+=c.ny*j/b.m;w+=c.nArm*j/b.I;
      if(deck){deckVx-=c.nx*j/deck.m;deckVy-=c.ny*j/deck.m;deckW-=c.dnArm*j/deck.I;}
    }
    const direction=Math.sign(throttle), req=Math.abs(throttle), signedSpeed=ux*b.vy-uy*b.vx;
    const reversing=direction!==0&&(direction*b.gear<0 ||
      ((!revised||!b.gear) && signedSpeed*direction<-.06));
    if(reversing)b.gear=0;
    else if(brake>.8&&Math.abs(signedSpeed)<.15)b.gear=0;
    else if(direction!==0&&b.gear===0&&brake<.80)b.gear=direction;
    else if(b.gear>0 && signedSpeed>3.4)b.gear=2;
    else if(b.gear===2 && signedSpeed<2.1)b.gear=1;
    const engagement=!reversing&&brake<.78&&b.gear ? req : 0;
    b.clutch+=(engagement-b.clutch)*(1-Math.exp(-3.2*DT));
    const ratio=(b.gear===2?4.4:b.gear<0?8.2:7.8)*7.2;
    const targetRpm=clamp(800+760*req+170*Math.abs(signedSpeed),800,2300);
    b.rpm+=(targetRpm-b.rpm)*(1-Math.exp(-4.4*DT));
    const rpmNorm=clamp((b.rpm-800)/600,0,1), smooth=rpmNorm*rpmNorm*(3-2*rpmNorm);
    b.appliedTorque=Math.min(740*(.72+.28*smooth),180000/(b.rpm*RAD*6))*b.clutch;
    const torqueForce=Math.sign(b.gear)*Math.min(62000,.85*ratio*b.appliedTorque/R);
    const stopForce=Math.max(brake,reversing?req:0)*85000/3;
    for(const c of rows)c.rim+=DT*(torqueForce/3)/EQ;

    for(let pass=0;pass<18;pass++){
      for(let k=0;k<3;k++){
        const i=(pass&1)?2-k:k, c=rows[i];
        if(c.load>0){
          let groundV=c.tx*vx+c.ty*vy+c.tArm*w;
          if(deck) {
            if(revised) {
              groundV-=c.tx*deckVx+c.ty*deckVy+c.dtArm*deckW;
              for(let j=0;j<3;j++) groundV+=T[i][j]*rows[j].impulse;
            } else {
              groundV-=c.tx*deck.vx+c.ty*deck.vy+c.dtArm*deck.w;
              groundV+=T[i][i]*c.impulse;
            }
          }
          const cap=p.mu*c.load*DT;
          const soft=stopForce>0&&Math.abs(groundV)<.45 ? 0 : .0012;
          const inverse=1/b.m+c.tArm*c.tArm/b.I+T[i][i]+1/EQ+soft;
          const next=clamp(c.impulse+(c.rim-groundV-soft*c.impulse)/inverse,-cap,cap);
          const j=next-c.impulse;
          c.impulse=next;c.rim-=j/EQ;vx+=c.tx*j/b.m;vy+=c.ty*j/b.m;w+=c.tArm*j/b.I;
        }
        const budget=(stopForce+.016*c.load)*DT;
        const brakeImpulse=clamp(c.brakeImpulse-c.rim*EQ,-budget,budget);
        c.rim+=(brakeImpulse-c.brakeImpulse)/EQ;
        c.brakeImpulse=brakeImpulse;
      }
    }

    // One equal/opposite commit, using actual contact arms. The live
    // illustration reports slip using true deck reactions for both branches.
    if(deck) {
      for(const c of rows) if(c.load>0){
        deckVx-=c.tx*c.impulse/deck.m; deckVy-=c.ty*c.impulse/deck.m; deckW-=c.dtArm*c.impulse/deck.I;
      }
      deck.vx=deckVx; deck.vy=deckVy; deck.w=deckW;
    }
    for(const c of rows){
      c.rim=clamp(c.rim,-28,28); // bounded illustration metrology, not a game constant
      c.phase=(c.phase-c.rim/R*DT)%TAU;
      if(!(c.load>0))continue;
      const groundV=c.tx*(vx-deckVx)+c.ty*(vy-deckVy)+c.tArm*w-c.dtArm*deckW;
      c.slipSpeed=c.rim-groundV;
      c.slip=clamp(c.slipSpeed/Math.max(.45,Math.abs(c.rim),Math.abs(groundV)),-1,1);
    }
    // Isolate the deck-side cross term on these same trial impulses; this
    // number does not compare the two trajectories or include engine changes.
    b.crossSpeed=0;
    for(let i=0;i<3;i++)if(rows[i].load>0){
      let extra=0;
      for(let j=0;j<3;j++)if(i!==j)extra+=T[i][j]*rows[j].impulse;
      b.crossSpeed=Math.max(b.crossSpeed,Math.abs(extra));
    }
    b.vx=vx;b.vy=vy;b.w=w;b.x+=vx*DT;b.y+=vy*DT;b.a+=w*DT;b.tick++;
    if(deck){deck.x+=deck.vx*DT;deck.y+=deck.vy*DT;deck.a+=deck.w*DT;}
    // No collision shape is invented for the chassis. The UI detects an
    // overturned/off-model state and waits for reset instead of scripting it upright.
    if(!Number.isFinite(b.x+b.y+b.a+b.vx+b.vy+b.w) || Math.abs(b.a-(p.grade||0)*RAD)>1.05 ||
       b.y<ground(b,p,b.x)-.3 || (deck&&Math.abs(deck.a)>.72)) b.error=1;
    if(revised)cameraStep(b);
  }

  function ctxFit(canvas) {
    const box=canvas.getBoundingClientRect();
    if(box.width<2||box.height<2)return null;
    const dpr=clamp(window.devicePixelRatio || 1,1,2.5);
    const w=box.width,h=box.height,pw=Math.round(w*dpr),ph=Math.round(h*dpr);
    if(canvas.width!==pw||canvas.height!==ph){canvas.width=pw;canvas.height=ph;}
    const g=canvas.getContext('2d');
    if(!g)return null;
    g.setTransform(pw/w,0,0,ph/h,0,0);
    return {g,w,h};
  }
  function line(g, pts, hue, width=1) {
    g.strokeStyle=hue;g.lineWidth=width;g.beginPath();g.moveTo(pts[0].x,pts[0].y);
    for(let j=1;j<pts.length;j++)g.lineTo(pts[j].x,pts[j].y);
    g.stroke();
  }
  function poly(g, pts, fill, border, width=1) {
    g.beginPath();g.moveTo(pts[0].x,pts[0].y);
    for(let j=1;j<pts.length;j++)g.lineTo(pts[j].x,pts[j].y);
    g.closePath();
    if(fill){g.fillStyle=fill;g.fill();}
    if(border){g.strokeStyle=border;g.lineWidth=width;g.stroke();}
  }
  function dot(g,x,y,r,fill,border) {
    g.beginPath();g.arc(x,y,r,0,TAU);
    if(fill){g.fillStyle=fill;g.fill();}
    if(border){g.strokeStyle=border;g.lineWidth=1;g.stroke();}
  }
  function arrow(g,a,b,hue,width=2) {
    const dx=b.x-a.x,dy=b.y-a.y,d=Math.hypot(dx,dy);
    if(d<1.6)return;
    const ux=dx/d,uy=dy/d,head=Math.min(8,d*.5);
    line(g,[a,b],hue,width);
    poly(g,[b,{x:b.x-head*(ux-.53*uy),y:b.y-head*(uy+.53*ux)},
      {x:b.x-head*(ux+.53*uy),y:b.y-head*(uy-.53*ux)}],hue);
  }
  function text(g,message,x,y,color='#ccdce7',size=11,weight=600) {
    g.fillStyle=color;g.font=weight+' '+size+'px system-ui, sans-serif';g.textAlign='left'; g.fillText(message,x,y);
  }
  function silhouette(g,b,project,accent,revised,ghost=false) {
    const p=(x,y)=>{const a=bodyPt(b,x,y);return project(a.x,a.y);};
    const shape=(path,fill,edge,width)=>poly(g,path.map(q=>p(q[0],q[1])),ghost?null:fill,edge||accent,width);
    if(ghost){g.save();g.globalAlpha=.73;g.setLineDash([6,4]);}
    // Authored for this schematic, NOT art or dimensions extracted from BVO3.
    shape([[-3.38,-.16],[-3.35,.96],[-3.12,1.56],[-1.80,1.56],[-1.46,1.15],[-1.35,.12],
      [3.24,.12],[3.32,-.22],[2.99,-.42],[-3.28,-.43]], '#17313a',accent,1.25);
    shape([[-1.18,.16],[-1.18,1.23],[-.90,1.48],[2.96,1.48],[3.30,1.25],[3.30,.16]],'#1b3946',accent,1.3);
    if(!ghost) {
      shape([[-3.03,1.36],[-1.88,1.36],[-1.68,1.09],[-1.71,.76],[-3.22,.76]],'#5494a7','#a1d9e3');
      shape([[-3.34,.11],[-3.03,.11],[-3.03,.37],[-3.34,.37]],'#fbe5a0','#fff3bf');
      shape([[3.12,.15],[3.32,.15],[3.32,-.04],[3.12,-.04]],'#e8888b','#f4bdba');
      shape([[-3.40,-.22],[3.32,-.22],[3.32,-.38],[-3.40,-.38]],'#0c1a25','#527685');
      for(const x of [-.84,-.14,.56,1.26,1.96,2.66]) line(g,[p(x,.30),p(x,1.31)],'#456478',1);
      const sign=p(-2.87,.49);text(g,'К-4310',sign.x,sign.y,'#daeff4',Math.max(7,Math.min(11,Math.abs(p(3,0).x-p(-3,0).x)/27)),800);
    }
    for(let i=0;i<3;i++){
      const c=b.contacts[i];
      const stroke=(c.load>0||revised)?c.stroke:0, u=p(WHEEL[i],LINE_WHEEL_Y), h=p(WHEEL[i],WHEEL_Y+stroke-SAG);
      if(!ghost){
        line(g,[u,h],c.load>0?'#abcbce':'#648b9c',2.4);
        const mid={x:(u.x+h.x)/2,y:(u.y+h.y)/2};
        dot(g,mid.x,mid.y,3,c.load>0?'#7ce4e2':'#82a2b7');
      }
      const r=Math.abs(project(b.x+R,b.y).x-project(b.x,b.y).x);
      dot(g,h.x,h.y,r,ghost?null:'#0b1720',accent);
      if(!ghost){
        dot(g,h.x,h.y,.72*r,null,'#3f596b');dot(g,h.x,h.y,.23*r,'#7096a5','#9fbacb');
        for(let j=0;j<5;j++){
          const a=c.phase+j*TAU/5;
          line(g,[{x:h.x+.29*r*Math.cos(a),y:h.y+.29*r*Math.sin(a)},
             {x:h.x+.65*r*Math.cos(a),y:h.y+.65*r*Math.sin(a)}],'#5b8392',1.25);
        }
      }
    }
    if(ghost)g.restore();
  }

  function scene(canvas,b,p,view,options) {
    const c=ctxFit(canvas);if(!c)return;
    const {g,w,h}=c; const zoom=Math.min(w/(view.width || 14.3),h/7.6,52);
    const pixel=(x,y)=>({x:w*.50+(x-view.x)*zoom,y:h*.59-(y-view.y)*zoom});
    const sky=g.createLinearGradient(0,0,0,h);sky.addColorStop(0,'#0e2031');sky.addColorStop(1,'#111a25');
    g.fillStyle=sky;g.fillRect(0,0,w,h);
    const left=view.x-w*.51/zoom,right=view.x+w*.51/zoom;
    const low=view.y-h*.41/zoom,high=view.y+h*.59/zoom;
    for(let x=Math.ceil(left);x<=right;x++)line(g,[pixel(x,low),pixel(x,high)],x%5===0?'#263d50':'#1c3041');
    for(let y=Math.ceil(low);y<=high;y++)line(g,[pixel(left,y),pixel(right,y)],y%5===0?'#263d50':'#1c3041');
    const groundPts=[];
    for(let x=left;x<right+.12;x+=.12)groundPts.push(pixel(x,ground(b,p,x)));
    const ys=h+h*.5, underside=b.deck?Math.max(9,zoom*.34):ys;
    const last=groundPts.length-1, slab=groundPts.slice();
    if(b.deck)for(let k=last;k>=0;k--)slab.push({x:groundPts[k].x,y:groundPts[k].y+underside});
    else{slab.push({x:groundPts[last].x,y:ys},{x:groundPts[0].x,y:ys});}
    poly(g, slab, b.deck?'#4c4542':p.rough?'#1a3e59':'#243948');
    line(g,groundPts,p.rough?'#80bde1':b.deck?'#e7b57b':'#92afb9',2);
    for(let x=Math.ceil(left*2)*.5;x<right;x+=.5){
      const y=ground(b,p,x);
      line(g,[pixel(x,y),pixel(x-.16,y-.15)],p.rough?'#5384a0':'#576c76',1);
    }
    if(options.ghost) silhouette(g,options.ghost,pixel,'#f2bf75',false,true);
    const tint=options.after?'#89dae6':'#f2bf75';
    if(options.after&&options.camera&&b.cam.ready) {
      const a=bodyPt(b,-2.36,1.78), box=pixel(a.x-b.cam.bx,a.y+b.cam.by);
      g.save();g.setLineDash([5,4]);g.strokeStyle='#b5ed9b';g.lineWidth=1.15;g.globalAlpha=.80;
      g.strokeRect(box.x,box.y,2*b.cam.bx*zoom,2*b.cam.by*zoom);g.restore();
      const f=pixel(a.x,a.y), t=pixel(a.x+b.cam.x,a.y+b.cam.y);
      dot(g,f.x,f.y,2.5,'#121d24','#b5ed9b');arrow(g,f,t,'#c7f7a7',2);
      text(g,'смещение камеры',clamp(box.x+4,7,Math.max(7,w-125)),clamp(box.y-5,12,h-10),'#c4f4a8',10);
    }
    silhouette(g,b,pixel,tint,options.after);
    if(options.forces) {
      for(let i=0;i<3;i++){
        const c=b.contacts[i];
        if(!(c.load>0))continue;
        const a=pixel(c.x,c.y), n=Math.min(1.7,c.load/42000), t=clamp(c.impulse/(DT*26000),-1.6,1.6);
        dot(g,a.x,a.y,2.5,'#d9ecee');
        arrow(g,a,pixel(c.x+c.nx*n,c.y+c.ny*n),'#78e1dd');
        arrow(g,a,pixel(c.x+c.tx*t,c.y+c.ty*t),'#ed8bb7');
        const sx=clamp(.19*c.slipSpeed,-1.2,1.2);
        arrow(g,pixel(c.x+c.nx*.15,c.y+c.ny*.15),
          pixel(c.x+c.nx*.15+c.tx*sx,c.y+c.ny*.15+c.ty*sx),'#f4c57c',1.4);
        text(g,'О'+(i+1),clamp(a.x+5,4,w-23),clamp(a.y+17,10,h-7),'#c2d6e0',10);
      }
      const m=pixel(b.x,b.y);
      dot(g,m.x,m.y,6,'#293527','#f6d17b');
      line(g,[{x:m.x-8,y:m.y},{x:m.x+8,y:m.y}],'#f6d17b',1.3);
      line(g,[{x:m.x,y:m.y-8},{x:m.x,y:m.y+8}],'#f6d17b',1.3);
      text(g,'ЦМ',m.x+9,m.y-6,'#fce099',10,800);
    }
    const scale=zoom*2;
    line(g,[{x:14,y:h-19},{x:14+scale,y:h-19}],'#b4c6cf',1.1);
    for(const x of [14,14+scale])line(g,[{x,y:h-23},{x,y:h-15}],'#b4c6cf',1.1);
    text(g,'2 м',18+scale,h-15,'#afc2ce',10,600);
    text(g,options.ghost?'ПУНКТИР / БЫЛО':'СХЕМА / НЕ КАДР ИГРЫ',13,17,'#90a9bb',9,700);
  }

  function truckData(telemetry) {
    const file='docs/telemetry/after_rework.json';
    const candidates=[telemetry?.after?.truck,telemetry?.series?.truck,telemetry?.documents?.[file]?.truck,telemetry?.truck];
    for(const obj of candidates)if(obj && (typeof obj.columns==='string'||Array.isArray(obj.columns)) && Array.isArray(obj.cases))return obj;
    return null;
  }
  function recordedCharts(root, manifest, telemetry) {
    const get=q=>root.querySelector(q);
    const select=get('[data-vttr-control="recording"]'), source=get('[data-vttr-source]');
    const metrics=get('[data-vttr-metrics]'), notes=get('[data-vttr-notes]'), oracle=get('[data-vttr-oracle]');
    const truck=truckData(telemetry);
    const log=truck?.cases.filter(r=>Array.isArray(r?.samples)&&r.samples.length&&Number.isFinite(r?.dt_s)&&r.dt_s>0) || [];
    if(!truck||!log.length){
      get('[data-vttr-charts]').hidden=true;
      select.disabled=true;select.append(new Option('Нет записи',''));
      source.dataset.vttrEvidence='missing';
      source.setAttribute('aria-label','Проверяемая запись Farseer отсутствует');
      source.classList.add('vt-unavailable');
      source.textContent='Нет рядов Farseer в telemetry_bundle.js. Графики не подменены симуляцией JS. Исторический baseline, если подключён, содержит сводки, а не парные траектории.';
      return { redraw(){}, dispose(){} };
    }
    const after=String(telemetry?.after_sha||manifest?.after_sha||'');
    const status=String(telemetry?.evidence?.after?.status||'');
    const reverseConflict=Boolean(telemetry?.after_sha && manifest?.after_sha && telemetry.after_sha!==manifest.after_sha);
    const verified=/^[a-f0-9]{40}$/i.test(after)&&telemetry?.preliminary===false&&!reverseConflict&&
      (/committed|verified|final/i.test(status)||telemetry?.after?.truck===truck||telemetry?.documents?.['docs/telemetry/after_rework.json']?.truck===truck)&&!(/preview|uncommitted|pending/i.test(status));
    source.dataset.vttrEvidence=verified?'farseer-committed':'farseer-preliminary';
    source.setAttribute('aria-label',verified?'Измеренный источник Farseer, зафиксированная версия':'Измеренный источник Farseer, предварительная версия');
    source.textContent=(verified?'Измерено на зафиксированном стенде':'Проверяемая запись, привязка к финальной ветке не подтверждена')+
      ' · Farseer '+String(truck.farseer||'версия не записана')+(after?' · '+after.slice(0,12):'')+
      ' · WheeledDynamics.Step → один World.Step на тик. Синтетическая сухая сцена, не реальный prefab и не JS.';
    if(!verified)source.classList.add('vt-unavailable');
    const columns=Array.isArray(truck.columns)?truck.columns:truck.columns.split(',').map(s=>s.trim());
    const ix=key=>columns.indexOf(key), iTime=ix('pre_step_time_s'), iContacts=ix('n_loaded'), iThrottle=ix('throttle'), iBrake=ix('brake');
    for(let i=0;i<log.length;i++){
      const c=log[i], name=labels[c.name]||String(c.name||'Сценарий');
      select.append(new Option(name+(c.grade_deg?' · '+fmt(c.grade_deg,1)+'°':'')+' · '+c.samples.length+' тиков',String(i)));
    }
    const drive=log.findIndex(c=>c.name==='gas_brake');
    select.value=String(Math.max(0,drive));
    const axColumns=(key,f,unit)=>[0,1,2].map(i=>({i:ix(key(i)),map:f,unit,label:['Передний','Средний','Задний'][i],color:COLORS[i],dash:i===1?[6,3]:i===2?[2,3]:[]}));
    const defs=[
      {key:'pitch',unit:'°',post:true,lines:[{i:ix('post_pitch_rad'),map:(v,r)=>v/RAD-(r.grade_deg||0),label:'Относительно уклона',unit:'°',color:COLORS[0],dash:[]}]},
      {key:'travel',unit:'см',post:false,lines:axColumns(i=>'signed_stroke'+i+'_m',v=>100*v,'см')},
      {key:'torque',unit:'Н·м',post:false,lines:[{i:ix('engine_torque_Nm'),map:v=>v,unit:'Н·м',label:'Двигатель',color:COLORS[0],dash:[]},
        {i:ix('clutch_torque_Nm'),map:v=>v,unit:'Н·м',label:'Сцепление',color:COLORS[1],dash:[6,3]}]},
      {key:'slip',unit:'%',post:false,lines:axColumns(i=>'slip_ratio'+i,v=>100*v,'%')}
    ];
    let current=null,pick=null;
    const handlers=new AbortController();
    const plot=(item)=>{
      const fit=ctxFit(item.canvas);if(!fit||!current)return;
      const {g,w,h}=fit, cx0=w<315?45:50, cx1=w-14, y0=12,y1=h-34;
      g.fillStyle='#0d1826';g.fillRect(0,0,w,h);
      const rows=current.samples, channels=item.lines.filter(it=>it.i>=0);
      if(!channels.length){
        text(g,'Нет измеренной колонки · н/д',13,24,'#ffd092',12);item.legend.textContent='Не рассчитано из скорости кузова';return;
      }
      const elapsed=i=>{const t=rows[i]?.[iTime];return (Number.isFinite(t)?t:i*current.dt_s)+(item.post?current.dt_s:0);};
      const loT=elapsed(0), span=Math.max(current.dt_s,elapsed(rows.length-1)-loT);
      let low=0,high=0, available=0;
      for(const row of rows)for(const ch of channels)if(Number.isFinite(row?.[ch.i])){
        const v=ch.map(row[ch.i],current);
        if(Number.isFinite(v)){low=Math.min(low,v);high=Math.max(high,v);available++;}
      }
      if(!available){text(g,'Нет валидных измерений · н/д',13,24,'#ffd092',12);item.legend.textContent='В записи нет валидного числа';return;}
      if(high-low<1e-8){low=-.1;high=.1;}
      const margin=(high-low)*.085;low-=margin;high+=margin;
      if(item.key==='slip'){low=Math.max(-100,low);high=Math.min(100,high);}
      const X=t=>cx0+(t-loT)/span*(cx1-cx0), Y=v=>y1-(v-low)/(high-low)*(y1-y0);
      const compact=v=>fmt(v,Math.abs(high-low)<1?2:Math.abs(high-low)<8?1:0);
      const grid='#253849';
      for(let j=0;j<5;j++){
        const d=j/4,y=y1-d*(y1-y0),x=cx0+d*(cx1-cx0), t=loT+span*d;
        line(g,[{x:cx0,y},{x:cx1,y}],grid);
        line(g,[{x,y:y0},{x,y:y1}],grid);
        text(g,compact(low+d*(high-low)),4,y+3,'#aec2d2',10,500);
        g.fillStyle='#afc4d2';g.font='500 10px system-ui';g.textAlign='center';g.fillText(fmt(t,span<1?2:1),x,y1+14);
      }
      text(g,item.unit,7,h-8,'#94aec4',10);text(g,'время, с',cx1-45,h-7,'#94aec4',10);
      if(low<0&&high>0)line(g,[{x:cx0,y:Y(0)},{x:cx1,y:Y(0)}],'#5d7286',.9);
      g.save();g.beginPath();g.rect(cx0,y0,cx1-cx0,y1-y0);g.clip();
      for(const ch of channels){
        g.strokeStyle=ch.color;g.lineWidth=1.65;g.setLineDash(ch.dash);g.beginPath();
        let pen=false;
        for(let i=0;i<rows.length;i++){
          const v=rows[i]?.[ch.i];
          if(!Number.isFinite(v)){pen=false;continue;}
          const u=ch.map(v,current); if(!Number.isFinite(u)){pen=false;continue;}
          const x=X(elapsed(i)),y=Y(u);
          if(pen)g.lineTo(x,y);else{g.moveTo(x,y);pen=true;}
        }
        g.stroke();
      }
      g.setLineDash([]);
      if(pick!=null){
        const i=clamp(pick,0,rows.length-1), x=X(elapsed(i));
        line(g,[{x,y:y0},{x,y:y1}],'#768b9b',1);
        for(const ch of channels)if(Number.isFinite(rows[i]?.[ch.i]))dot(g,x,Y(ch.map(rows[i][ch.i],current)),3.2,ch.color,'#0d1826');
      }
      g.restore();
      item.legend.replaceChildren();
      for(const ch of channels){
        const badge=document.createElement('span'), color=document.createElement('i');
        color.className='vt-dot';color.style.setProperty('--dot',ch.color);
        const val=pick!=null?rows[pick]?.[ch.i]:undefined;
        badge.append(color,document.createTextNode(ch.label+(pick!=null?' '+fmt(ch.map(val,current),2)+' '+ch.unit:'')));
        item.legend.append(badge);
      }
    };
    for(const item of defs){
      item.canvas=get('[data-vttr-plot="'+item.key+'"]');
      item.legend=get('[data-vttr-legend="'+item.key+'"]');
      item.canvas.tabIndex=0;
      item.canvas.title='Наведите указатель или используйте стрелки ← и → для выбора тика';
      item.canvas.addEventListener('pointermove',ev=>{
        if(!current)return;
        const box=item.canvas.getBoundingClientRect(), left=box.width<315?45:50;
        const t=clamp((ev.clientX-box.left-left)/(box.width-14-left),0,1);
        pick=Math.round((current.samples.length-1)*t); redraw();
      },{signal:handlers.signal});
      item.canvas.addEventListener('pointerleave',()=>{pick=null;redraw();},{signal:handlers.signal});
      item.canvas.addEventListener('keydown',ev=>{
        if(!current||!['ArrowLeft','ArrowRight','Home','End'].includes(ev.key))return;
        ev.preventDefault();
        pick=ev.key==='Home'?0:ev.key==='End'?current.samples.length-1:clamp((pick??0)+(ev.key==='ArrowRight'?1:-1),0,current.samples.length-1);
        redraw();
      },{signal:handlers.signal});
    }
    function redraw(){
      if(!current)return;
      for(const item of defs)plot(item);
      const row=pick==null?null:current.samples[pick];
      const time=row?.[iTime];
      notes.textContent=row
        ? 'Тик '+pick+' · до шага '+fmt(Number.isFinite(time)?time:pick*current.dt_s,3)+' с · газ '+fmt((row[iThrottle]??NaN)*100,0)+'% · тормоз '+fmt((row[iBrake]??NaN)*100,0)+'% · нагружено '+fmt(row[iContacts],0)+' / 3. Тангаж показан на времени после шага.'
        : 'Наведите на график или выберите тик клавишами ← / →. Ход, силы, момент и скольжение относятся к решению до World.Step; тангаж — к результату после шага. Кривые импульсов здесь не реконструируются из кадров.';
    }
    function choose(){
      current=log[Number(select.value)]||log[0];pick=null;
      metrics.replaceChildren();
      const p=current, impulse=p.free_deck_max_abs_momentum_residual_x_kg_m_s;
      const values=[
        p.samples.length+' тиков / '+fmt(p.dt_s*1000,2)+' мс',
        Number.isFinite(p.mass_kg)?fmt(p.mass_kg/1000,2)+' т':null,
        Number.isFinite(p.max_total_load_N)?'Пик опоры '+fmt(p.max_total_load_N/1000,1)+' кН':null,
        Number.isFinite(p.max_spin_rad_s)?'Пик |ω| '+fmt(p.max_spin_rad_s/RAD,2)+' °/с':null,
        Number.isFinite(p.airborne_ticks)?'В воздухе '+p.airborne_ticks+' тиков':null,
        Number.isFinite(p.final_speed_m_s)?'Скорость в конце '+fmt(p.final_speed_m_s,3)+' м/с':null,
        p.name==='free_deck'&&Number.isFinite(impulse)?'Макс. остаток ΔPₓ '+precise(impulse)+' кг·м/с':null
      ];
      for(const val of values)if(val){const badge=document.createElement('span');badge.textContent=val;metrics.append(badge);}
      redraw();
    }
    const o=truck.support_oracle;
    if(o&&Number.isFinite(o.max_velocity_error_m_s)&&Number.isFinite(o.same_fixture_diagonal_only_counterfactual_error_m_s)){
      const scale=(x)=>x>0?clamp((Math.log10(x)+8)/8*100,1,100):0;
      const entry=(label,num,color)=>'<article><span>'+label+'</span><i aria-hidden="true"><b style="width:'+scale(num)+'%;background:'+color+'"></b></i><strong>'+esc(precise(num))+' м/с</strong></article>';
      oracle.innerHTML='<h4>Устойчивость импульсного расчёта</h4><p class="vt-quiet">Максимальный остаток относительной скорости, логарифмическая шкала 10⁻⁸…1 м/с.</p>'+
        entry('Новая строка опоры',o.max_velocity_error_m_s,'#76dcfa')+
        entry('Только диагональ, те же импульсы',o.same_fixture_diagonal_only_counterfactual_error_m_s,'#f4c57c')+
        (Number.isFinite(o.tolerance_m_s)?entry('Допуск сравнения',o.tolerance_m_s,'#aec59d'):'')+
        '<p class="vt-quiet">'+esc(String(o.samples??'Не указано'))+' сравнений с настоящими импульсами Farseer. Контроль «только диагональ» использует те же импульсы, а не отдельный прогон старого движка. '+(o.distinct_deck_cross_term===0?'У разных опор перекрёстный член = 0.':'')+'</p>';
    }
    select.addEventListener('change',choose,{signal:handlers.signal});
    choose();
    return {redraw,dispose:()=>handlers.abort()};
  }

  ns.renderTruckPhysicsSim = function renderTruckPhysicsSim(container, manifest, telemetry) {
    if(!container || typeof container.replaceChildren!=='function')return;
    if(active.has(container))active.get(container)();
    const root=document.createElement('section');root.className='vttr';root.dataset.vttrModule='truck';
    root.innerHTML=sectionMarkup();container.replaceChildren(root);
    const get=q=>root.querySelector(q);
    const ctl=key=>get('[data-vttr-control="'+key+'"]');
    const panel=key=>get('[data-vttr-panel="'+key+'"]');
    const state=key=>get('[data-vttr-state="'+key+'"]');
    const axles=key=>get('[data-vttr-axles="'+key+'"]');
    const can0=get('[data-vttr-scene="before"]'), can1=get('[data-vttr-scene="after"]');
    const tim=get('[data-vttr-time]'), hint=get('[data-vttr-hint]');
    const sha=(x)=>typeof x==='string'&&/^[a-f0-9]{7,40}$/i.test(x)?x.slice(0,12):'';
    get('[data-vttr-rev="before"]').textContent='main '+(sha(manifest?.main_sha||telemetry?.main_sha) || '·');
    const end=sha(manifest?.after_sha||telemetry?.after_sha);
    get('[data-vttr-rev="after"]').textContent=(telemetry?.preliminary===false?'HEAD ':'кандидат ')+(end||'·');
    const paths=new Set(['WheeledDynamics.cs','WheeledDrive.cs','WheelSupportSolver.cs','TruckAxleFrame.cs','TruckVisualPose.cs','TruckRideLead.cs','TruckRoadCamera.cs']);
    const stageNames={phase_a_15949e4:'Этап A', phase_b_rework:'Этап B', both:'A + B'};
    for(const file of manifest?.files || []){
      if(typeof file?.path!=='string'||!paths.has(file.path.split('/').pop()))continue;
      const li=document.createElement('li'), code=document.createElement('code');
      code.textContent=file.path;li.append(code);
      const tag=stageNames[file.stage];if(tag)li.append(' · '+tag);
      get('[data-vttr-files]').append(li);
    }
    for(const key of ['before','after']){
      const rows=axles(key);
      for(let i=0;i<3;i++){
        const tr=rows.insertRow();tr.insertCell().textContent=['Передний','Средний','Задний'][i];
        for(let j=0;j<4;j++)tr.insertCell().textContent='—';
      }
    }
    const record=recordedCharts(root,manifest,telemetry);
    const handlers=new AbortController();
    let before, after, chosen, running=!window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    let previous=null, sample=-1, acc=0, request=0, visible=true, disposed=false;
    const center={x:0,y:.30,width:14.3};
    const redraw=(refresh=false)=>{
      renderVisual();
      if(refresh) updateNumbers(true);
    };
    function updatePlay(){
      ctl('play').textContent=running?'Пауза':'Пуск';
      ctl('play').setAttribute('aria-pressed',String(running));
      ctl('play').setAttribute('aria-label',running?'Приостановить схему':'Запустить схему');
      root.dataset.vttrRunning=String(running);
      ctl('step').disabled=running || Boolean(before?.error||after?.error);
    }
    function updateNumbers(force=false){
      if(!before||!after)return;
      if(!force&&Math.floor(after.tick/6)===sample)return;
      sample=Math.floor(after.tick/6);
      root.dataset.vttrTick=String(after.tick);
      tim.textContent='Шаг '+after.tick+' · '+fmt(after.tick*DT,2)+' с'+(after.error||before.error?' · предел схемы':'');
      for(const [key,b,hasRocker] of [['before',before,false],['after',after,true]]){
        state(key).textContent=fmt(-Math.cos(b.a)*b.vx-Math.sin(b.a)*b.vy,2)+' м/с вперёд · '+fmt((b.a-chosen.grade*RAD)/RAD,1)+'° тангаж · '+fmt(b.rpm,0)+' об/мин'+(chosen.deck?' · Δv соседей '+fmt(b.crossSpeed??0,4)+' м/с'+(hasRocker?'':' (пропущено)'):'');
        const rows=axles(key).rows;
        for(let i=0;i<3;i++){
          const c=b.contacts[i], values=[fmt(c.load/1000,2),fmt(c.impulse/(1000*DT),2),
            (c.load>0||hasRocker)?fmt(100*c.stroke,1):'0,0*',c.load>0?fmt(100*c.slip,1):'—'];
          for(let j=0;j<4;j++)rows[i].cells[j+1].textContent=values[j];
          rows[i].cells[3].title=c.load>0||hasRocker?'Знаковый ход ступицы':'Без контакта: нулевой байт старой позы, не измерение';
        }
      }
    }
    function reset(){
      const payload=ctl('payload').checked?5400:0;
      chosen=presets[ctl('terrain').value]||presets.flat;
      hint.textContent=chosen.text;
      before=makeState(chosen,payload);after=makeState(chosen,payload);
      center.x=.5*(before.x+after.x);center.y=ground(after,chosen,center.x)+1.2;
      cameraStep(after);
      acc=0;previous=null;sample=-1;
      updatePlay(); updateNumbers(true); renderVisual(); schedule();
    }
    function tick(){
      const gas=clamp(Number(ctl('throttle').value)/100,-1,1), brake=clamp(Number(ctl('brake').value)/100,0,1);
      advance(before,chosen,gas,brake,false);advance(after,chosen,gas,brake,true);
      if(before.error||after.error){
        running=false;
        hint.textContent=chosen.text+' Предел 2D-схемы. Нажмите «Сброс», чтобы снова поставить машину.';
        updatePlay();updateNumbers(true);
      }
    }
    function renderVisual(){
      if(!after)return;
      const mode=ctl('compare').value;
      const follows=mode==='after'?after.x:.5*(before.x+after.x);
      center.x=follows;
      center.y=ground(after,chosen,follows)+1.25;
      center.width=14.3+(mode==='after'?0:Math.max(0,Math.abs(before.x-after.x)-3.5));
      const opts={forces:ctl('forces').checked,camera:ctl('camera').checked};
      panel('before').hidden=mode!=='split';root.dataset.vttrCompare=mode;
      if(mode==='split')scene(can0,before,chosen,center,{...opts,after:false});
      scene(can1,after,chosen,center,{...opts,after:true,ghost:mode==='overlay'?before:null});
    }
    function schedule(){
      if(!request && running && visible && !disposed)request=requestAnimationFrame(loop);
    }
    function loop(ms){
      request=0;
      if(!root.isConnected || disposed){dispose();return;}
      if(!running||!visible)return;
      const elapsed=previous==null?0:Math.min(.10,Math.max(0,(ms-previous)*.001));
      previous=ms;acc+=elapsed;
      for(let n=0;acc+1e-9>=DT&&n<6&&running;n++){tick();acc=Math.max(0,acc-DT);}
      redraw();updateNumbers();schedule();
    }
    ctl('terrain').addEventListener('change',reset,{signal:handlers.signal});
    ctl('payload').addEventListener('change',reset,{signal:handlers.signal});
    for(const key of ['throttle','brake'])ctl(key).addEventListener('input',()=>{
      const el=get('[data-vttr-value="'+key+'"]');el.value=ctl(key).value+'%';
    },{signal:handlers.signal});
    for(const key of ['compare','forces','camera'])ctl(key).addEventListener('change',()=>redraw(true),{signal:handlers.signal});
    ctl('play').addEventListener('click',()=>{
      if(before.error||after.error){running=true;reset();return;}
      running=!running;previous=null;acc=0;updatePlay();
      if(!running&&request){cancelAnimationFrame(request);request=0;}
      redraw(true);schedule();
    },{signal:handlers.signal});
    ctl('step').addEventListener('click',()=>{if(!running&&!before.error&&!after.error){tick();redraw(true);}},{signal:handlers.signal});
    ctl('reset').addEventListener('click',reset,{signal:handlers.signal});
    const ro=typeof ResizeObserver==='function'?new ResizeObserver(()=>{if(!disposed){redraw();record.redraw();}}):null;
    const io=typeof IntersectionObserver==='function'?new IntersectionObserver(entries=>{
      visible=entries.some(e=>e.isIntersecting);previous=null;acc=0;
      if(visible){redraw();record.redraw();schedule();}
      else if(request){cancelAnimationFrame(request);request=0;}
    }):null;
    ro?.observe(root);
    io?.observe(root);
    if(!ro)window.addEventListener('resize',()=>{redraw();record.redraw();},{signal:handlers.signal});
    function dispose(){
      if(disposed)return;disposed=true;
      handlers.abort();record.dispose();ro?.disconnect();io?.disconnect();
      if(request){cancelAnimationFrame(request);request=0;}
      if(active.get(container)===dispose)active.delete(container);
    }
    active.set(container,dispose);
    reset();
    return dispose;
  };
}());
