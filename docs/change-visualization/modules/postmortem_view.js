(() => {
  "use strict";
  const modules = window.VostokModules;
  const lanes = [
    {
      title:"Свет: не смешивать единицы", bug:"overexposure",
      why:"Проверки нулевого вклада и одного источника не ограничивали взаимодействие ненулевой нативной амплитуды N с дополнительной мощностью P. Белый участок старого кадра не доказывал пересвет.",
      guard:"Проверять исполнение обеих ветвей HLSL на одной системе единиц. Раздельно фиксировать RGB/A, формат, нативный вклад, источник света и знаменатель для каждой доли по каналам. Не заменять нативную LOS."
    },
    {
      title:"Снег: проверить прошлое камеры", bug:"snow_continuity",
      why:"Две проекции после одного интегрирования не обнаруживают, что прошлая камера сдвинула точку выборки ветра. Номер места в пуле не доказывает идентичность частицы.",
      guard:"Сравнивать W и скорость общих StableId по двум независимым историям с той же погодой и конечной камерой. Сохранять births, deaths и перекрытие. Отделять физическое укрытие от экранной апертуры."
    },
    {
      title:"Грузовик: неподвижный пол — не динамическая опора", bug:"truck_physics",
      why:"Даже устойчивый кузов на уклоне не показывает ошибку касательного взаимодействия нескольких колёс с одним движущимся телом.",
      guard:"Приложить парные силы один раз до нативного World.Step. Проверить подвижную общую и раздельные опоры, изменение импульса, уклоны, падение и торможение. Не называть 2D‑тангаж креном реального меша."
    },
    {
      title:"Интеграция: не глотать нативный сбой", bug:"architecture",
      why:"Факт установки патча и возвращение из finalizer ничего не говорят о правильной точке вставки или сохранности частично записанного кадра.",
      guard:"Проверять сигнатуры и границы IL по движку. Неизвестный IL: одно предупреждение, отмена только необязательного адаптера, сохранность других владельцев. Факт живого показа проверяется отдельно."
    },
    {
      title:"Проверка: у каждого числа свой домен", bug:"",
      why:"Исторический PNG без версии DLL, карты и времени не измеряет изменение между двумя SHA. Нулевые аллокации прогретого участка не означают 0 Б за весь кадр.",
      guard:"Сохранять провальный контрпример, положительный контроль, команды, seed, число наблюдений, допуск и backend. Отдельно закрывать офлайн‑инварианты и приёмку живой сборки."
    }
  ];
  const evidence = [
    ["Исходник / IL","Привязка формул, форматов и границ вызовов. Это чтение и структурная проверка, не кадр игры."],
    ["Офлайн‑измерение","Фиксированные входы и запуск ядра, HLSL либо тел Farseer. Учитывать тестовый домен, команды и единицы."],
    ["Демонстрационная модель","Интерактивная иллюстрация или расчёт. Не новая игровая телеметрия."],
    ["Историческое наблюдение","Старое изображение или сборка без подтверждённого происхождения. Не измерение разницы на этом SHA."],
    ["Живая приёмка","Нужны подлинные DLL, оба MGFX v8, исходная карта, префаб, кадры SP/Hybrid MP и профилирование драйвера."]
  ];
  const asArray = x => Array.isArray(x) ? x : [];
  const finiteCount = x => Array.isArray(x) && x.length > 0;
  const number = new Intl.NumberFormat("ru");

  modules.renderPostmortem = (container, manifest, telemetry) => {
    const {put, openExplorer} = window.VostokAtlas;
    const docs = telemetry?.text_documents || {};
    const after = telemetry?.after || null;
    const commands = asArray(after?.commands);
    const release = after?.release;
    const act = document.getElementById("tab-diff");
    const go = bug => { openExplorer({bug,reset:true}); act?.focus(); };
    const grid = put(container,"div",null,{class:"post-grid"});
    const map = put(grid,"section",null,{class:"atlas-card","aria-labelledby":"post-map-title"});
    put(map,"p","ПРИЧИНА → ПРАВИЛО",{class:"eyebrow"});
    put(map,"h2","Постмортем → AGENTS.md",{id:"post-map-title"});
    put(map,"p","Карта показывает, что проверять в следующем изменении. Строки ниже не являются отдельными замерами.",{class:"muted fine post-source"});
    const flow = put(map,"div",null,{class:"post-flow"});
    lanes.forEach((lane,i) => {
      const row = put(flow,"article",null,{class:"post-lane"});
      const head = put(row,"header",null);
      put(head,"span",String(i+1).padStart(2,"0"),{class:"post-index","aria-hidden":"true"});
      put(head,"h3",lane.title);
      const from = put(row,"div",null,{class:"post-box from"});
      put(from,"strong","ПРОБЕЛ В ПРОВЕРКЕ"); put(from,"p",lane.why);
      put(row,"span","→",{class:"arrow","aria-hidden":"true"});
      const to = put(row,"div",null,{class:"post-box to"});
      put(to,"strong","ПРАВИЛО ПРИЁМКИ"); put(to,"p",lane.guard);
      if (lane.bug) {
        const button = put(row,"button","Открыть изменённые файлы ↗",{type:"button",class:"action","aria-label":"Открыть изменённые файлы: " + lane.title});
        button.addEventListener("click",() => go(lane.bug));
      }
    });

    const guide = put(grid,"div",null,{class:"post-flow"});
    const bounds = put(guide,"section",null,{class:"atlas-card","aria-labelledby":"proof-title"});
    put(bounds,"p","ДОМЕНЫ ДОКАЗАТЕЛЬСТВ",{class:"eyebrow"});
    put(bounds,"h2","Замер не равен скриншоту",{id:"proof-title"});
    const cats = put(bounds,"ul",null,{class:"evidence-key"});
    for (const [label,definition] of evidence) {
      const item = put(cats,"li",null);
      put(item,"strong",label + ". ");
      item.append(document.createTextNode(definition));
    }

    const run = put(guide,"section",null,{class:"atlas-card run-guide","aria-labelledby":"inspector-guide-title"});
    put(run,"p","ПРОВЕРКА В ДВИЖКЕ",{class:"eyebrow"});
    put(run,"h2","Как включить F8",{id:"inspector-guide-title"});
    const inspectorVerifiedInSource = Array.isArray(manifest?.files) &&
      manifest.files.some(f=>f.path === "Source/Client/Diagnostics/InspectorModule.cs");
    if (inspectorVerifiedInSource) {
      const steps = put(run,"ol",null);
      const start = put(steps,"li",null);
      start.append(document.createTextNode("Нужен диагностический клиент "));
      put(start,"code","CLIENT && SNOW_RD");
      start.append(document.createTextNode(" и запущенный локальный раунд SP. В обычном клиенте и на сервере этой команды нет."));
      const second = put(steps,"li",null);
      second.append(document.createTextNode("В игровом окне, закрыв консоль и выйдя из поля ввода, нажмите "));
      put(second,"kbd","F8"); second.append(document.createTextNode(". Отпускание и новое нажатие переключают панель."));
      const commandsItem = put(steps,"li",null);
      commandsItem.append(document.createTextNode("Либо в локальной консоли: "));
      put(commandsItem,"code","vostok_inspect on|off|snow|truck|camera");
      commandsItem.append(document.createTextNode(". Световые пары: "));
      put(commandsItem,"code","vostok_inspect light map|scene|power");
      commandsItem.append(document.createTextNode(" (укажите один режим)."));
      put(steps,"li","Наведите мышь на графику: курсор сравнивает одну UV‑точку. Смотрите формат, номер измеренного кадра и число проб. Для LocalPower нет процента белого; отсутствующий проход показывает N/A.");
      const note = put(run,"p","Порог шкалы Color: «белое» — все RGB ≥ 250; «клиппинг» — любой RGB = 255. Это редкие отсчёты, не гистограмма полного кадра.",{class:"muted fine"});
      note.classList.add("post-source");
    } else {
      put(run,"p","Манифест не подтверждает наличие исходника инспектора в этом срезе.",{class:"post-missing post-source"});
    }

    const record = put(container,"section",null,{class:"atlas-card","aria-labelledby":"run-evidence-title"});
    put(record,"p","СНИМОК ПРОГОНОВ",{class:"eyebrow"});
    put(record,"h2","Протокол приёмки",{id:"run-evidence-title"});
    if (commands.length) {
      const passed = commands.filter(command=>command.exit===0).length;
      put(record,"p",number.format(passed) + " / " + number.format(commands.length) +
        " команд из приложенного протокола завершились с кодом 0. Это не число игровых сценариев.",{class:"post-source"});
      const results = put(record,"details",null,{class:"literal-details"});
      put(results,"summary","Все команды и коды выхода");
      put(results,"pre",commands.map(c => "[" + (c.stage || "—") + "] exit=" + (c.exit ?? "—") +
        "\n" + (Array.isArray(c.argv) ? JSON.stringify(c.argv) : String(c.argv || "—"))).join("\n\n"),
        {tabindex:"0","aria-label":"Массивы аргументов и коды выхода"});
    } else {
      put(record,"p","Подтверждённый список команд «после» не приложен.",{class:"post-missing post-source"});
    }
    const live = typeof release?.status === "string" ? release.status : "";
    if (live) {
      put(record,"p",live === "NOT_VERIFIED_LIVE" ? "Живая/визуальная приёмка не подтверждена." :
        "Статус живой приёмки из протокола: " + live,{class:live === "NOT_VERIFIED_LIVE" ? "post-missing post-source" : "post-source"});
    } else {
      put(record,"p","Живая приёмка в этом пакете не заявлена.",{class:"post-missing post-source"});
    }
    if (finiteCount(release?.missing_evidence)) {
      const blocked = put(record,"ul",null,{class:"evidence-key"});
      for (const one of release.missing_evidence) put(blocked,"li",one);
    }

    const sources = put(container,"section",null,{class:"atlas-card post-docs","aria-labelledby":"post-sources-title"});
    put(sources,"p","ПОЛНЫЕ ТЕКСТЫ ИСТОЧНИКОВ",{class:"eyebrow"});
    put(sources,"h2","Постмортем и правила репозитория",{id:"post-sources-title"});
    put(sources,"p","Разметка Markdown показана буквальным текстом из офлайн‑пакета.",{class:"muted fine post-source"});
    for (const name of ["docs/AI_POSTMORTEM.md","AGENTS.md","docs/ARCHITECTURE_CONTRACT.md"]) {
      const row = put(sources,"details",null,{class:"literal-details"});
      const data = Object.hasOwn(docs,name) ? docs[name] : null;
      const literal = typeof data === "string" ? data : typeof data?.text === "string" ? data.text : null;
      put(row,"summary",name + (literal === null ? " · отсутствует" : ""));
      if (literal !== null) put(row,"pre",literal,{tabindex:"0","aria-label":name,dir:"auto"});
      else put(row,"p","Источник не включён в текущий пакет; текст правил не подменён.",{class:"post-missing"});
    }
    const foot = put(sources,"p",null,{class:"post-foot post-source"});
    for (const path of ["docs/AI_POSTMORTEM.md","AGENTS.md","docs/ARCHITECTURE_CONTRACT.md"]) {
      if (Array.isArray(manifest?.files) && manifest.files.some(f=>f.path===path)) {
        put(foot,"a","В diff: "+path,{class:"action",href:window.VostokAtlas.fileLink(path)});
      }
    }
  };
})();
