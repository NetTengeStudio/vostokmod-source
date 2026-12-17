(() => {
  "use strict";
  const modules = window.VostokModules;
  const list = x => Array.isArray(x) ? x : x === undefined || x === null || x === "" ? [] : [x];
  const str = x => x === undefined || x === null ? "" : typeof x === "string" ? x : JSON.stringify(x);
  const key = x => str(x).toLocaleLowerCase("ru");
  const nf = new Intl.NumberFormat("ru");
  const natural = new Intl.Collator("ru",{numeric:true,sensitivity:"base"});
  const stageNames = {
    phase_a_15949e4:"Этап A · phase_a_15949e4",
    phase_b_rework:"Этап B · phase_b_rework",
    both:"Оба этапа · both"
  };
  const statusNames = {
    A:"Добавлен", M:"Изменён", R:"Переименован", D:"Удалён",
    C:"Скопирован", T:"Смена типа", U:"Конфликт", X:"Неизвестный", B:"Переписан"
  };
  const statusesByText = {
    added:"A", modified:"M", renamed:"R", deleted:"D", copied:"C", typechanged:"T",
    unmerged:"U", unknown:"X", broken:"B"
  };
  const glyph = {context:" ",add:"+",delete:"-",note:""};
  const statusOf = f => {
    const raw = str(f.status_code).charAt(0).toUpperCase();
    return raw && Object.hasOwn(statusNames, raw) ? raw : statusesByText[key(f.status).replace(/[-_ ]/g,"")] || str(f.status) || "?";
  };
  const num = n => Number.isInteger(n) && n >= 0 ? nf.format(n) : "—";

  modules.renderDiffExplorer = (container, manifest) => {
    const atlas = window.VostokAtlas;
    const put = atlas.put;
    const dataset = (Array.isArray(manifest?.files) ? manifest.files : []).slice().sort((a,b) => natural.compare(str(a.path), str(b.path)));
    const byPath = new Map(dataset.map(f => [f.path,f]));
    const allPaths = new Set(byPath.keys());
    const normalized = dataset.map(f => {
      const flags = {
        status:statusOf(f), subsystem:str(f.subsystem || "other"),
        stage:str(f.stage || "—"), bugs:list(f.linked_global_bug).map(str)
      };
      return { file:f, ...flags, pre: key([
        f.path,f.old_path, f.status, f.status_code, flags.subsystem, atlas.subsystem(flags.subsystem), f.stage,
        f.old_hack_or_bug, f.new_technology_or_fix, ...list(f.changed_symbols), ...list(f.linked_tests), ...flags.bugs
      ].filter(x=>x!=null).map(str).join("\n")) };
    });
    let selected = null, selectedButton = null, layout = "unified";
    let filterList = normalized, chosenButtons = new Map();

    const settings = put(container,"form",null,{class:"atlas-card diff-filters","aria-label":"Поиск по реестру изменений"});
    settings.addEventListener("submit",e=>e.preventDefault());
    const searchCell = put(settings,"div",null,{class:"filter-cell filter-search"});
    put(searchCell,"label","Найти путь, символ, тест или описание",{for:"diff-search"});
    const search = put(searchCell,"input",null,{type:"search",id:"diff-search",placeholder:"Например: SnowVolume, DrawMap, TruckAxleFrame",autocomplete:"off",spellcheck:"false"});
    const distinct = values => [...new Set(values.filter(Boolean))].sort(natural.compare);

    function menu(id,title,values,label) {
      const cell = put(settings,"div",null,{class:"filter-cell"});
      put(cell,"label",title,{for:id});
      const select = put(cell,"select",null,{id});
      put(select,"option","Все",{value:""});
      for (const v of values) put(select,"option",label(v),{value:v});
      return select;
    }
    const filters = {
      subsystem: menu("diff-subsystem","Подсистема",distinct(normalized.map(x=>x.subsystem)),atlas.subsystem),
      status: menu("diff-status","Статус",distinct(normalized.map(x=>x.status)),v => (statusNames[v] || v) + " (" + v + ")"),
      bug: menu("diff-bug","Глобальный дефект",distinct(normalized.flatMap(x=>x.bugs)),atlas.bug),
      stage: menu("diff-stage","Этап", Object.keys(stageNames).concat(distinct(normalized.map(x=>x.stage).filter(x=>!Object.hasOwn(stageNames,x)))),
        v => stageNames[v] || v)
    };
    const settingsFoot = put(settings,"div",null,{class:"filter-bottom"});
    const fullLabel = put(settingsFoot,"label",null);
    const full = put(fullLabel,"input",null,{type:"checkbox",id:"diff-code-search"});
    put(fullLabel,"span","Искать и в строках diff");
    const reset = put(settingsFoot,"button","Сбросить фильтры",{type:"button",class:"action"});

    const layoutRoot = put(container,"div",null,{class:"diff-layout"});
    const listing = put(layoutRoot,"section",null,{class:"atlas-card diff-results","aria-labelledby":"diff-list-heading"});
    put(listing,"h2","Файлы",{id:"diff-list-heading"});
    const counter = put(listing,"p",null,{id:"diff-list-counter",class:"diff-count",role:"status","aria-live":"polite"});
    const rows = put(listing,"ul",null,{class:"diff-list","aria-describedby":"diff-list-counter"});
    const detail = put(layoutRoot,"article",null,{class:"atlas-card diff-detail","aria-label":"Выбранный файл",tabindex:"0"});

    function replaceHash(hash) {
      if (location.hash === hash) return;
      history.replaceState({tab:"diff"},"",hash);
    }
    function clear() {
      search.value = "";
      full.checked = false;
      for (const s of Object.values(filters)) s.value = "";
    }
    function matches(x, tokens) {
      if ((filters.subsystem.value && x.subsystem !== filters.subsystem.value) ||
          (filters.status.value && x.status !== filters.status.value) ||
          (filters.stage.value && x.stage !== filters.stage.value) ||
          (filters.bug.value && !x.bugs.includes(filters.bug.value))) return false;
      return tokens.every(token => x.pre.includes(token) || (full.checked && x.file.content_mode !== "redacted" && x.file.redacted !== true &&
        list(x.file.diff_hunks).some(h => list(h.lines).some(line => key(line.text).includes(token)))));
    }
    function reflectSelection() {
      if (selectedButton) { selectedButton.tabIndex = -1; selectedButton.removeAttribute("aria-current"); }
      selectedButton = chosenButtons.get(selected?.path) || null;
      if (selectedButton) { selectedButton.tabIndex = 0; selectedButton.setAttribute("aria-current","true"); }
    }
    function buildList(prefer) {
      const tokens = key(search.value.trim()).split(/\s+/).filter(Boolean);
      filterList = normalized.filter(x => matches(x,tokens));
      rows.replaceChildren();
      chosenButtons = new Map();
      counter.textContent = nf.format(filterList.length) + " / " + nf.format(dataset.length) + " файлов";
      if (!filterList.length) {
        put(rows,"li",dataset.length ? "Нет совпадений. Измените условия или сбросьте фильтры." :
          "Реестр файлов не загружен.",{class:"empty-message"});
      }
      for (const x of filterList) {
        const f = x.file;
        const li = put(rows,"li",null);
        const b = put(li,"button",null,{type:"button",class:"file-result",tabindex:"-1"});
        // Status is conveyed by a letter as well as color.
        const cls = ({A:"added",D:"deleted",R:"renamed",C:"copied"})[x.status] || "changed";
        put(b,"span",x.status,{class:"file-code "+cls,"aria-label": statusNames[x.status]||x.status});
        put(b,"span",f.path,{class:"path",dir:"ltr"});
        const extra = f.content_mode === "redacted" ? " · Ограничено" : f.content_mode === "metadata_only" ? " · Метаданные" : "";
        put(b,"span","+" + num(f.additions) + " / −" + num(f.deletions) + extra,{class:"file-subline"});
        b.addEventListener("click",() => choose(f,true));
        chosenButtons.set(f.path,b);
      }
      rows.scrollTop = 0;
      const path = prefer || selected?.path;
      const found = chosenButtons.has(path) ? byPath.get(path) : filterList[0]?.file || null;
      if (found !== selected || detail.childNodes.length === 0) choose(found,false);
      else reflectSelection();
    }
    function choose(file, updateAddress) {
      selected = file;
      reflectSelection();
      drawDetail();
      if (updateAddress && file) replaceHash(atlas.fileLink(file.path));
    }
    function apply(spec) {
      if (!spec || typeof spec !== "object") return;
      if (spec.reset || spec.path) clear();
      for (const [k,s] of Object.entries(filters)) if (typeof spec[k] === "string") s.value = spec[k];
      if (typeof spec.query === "string") search.value = spec.query;
      buildList(spec.path);
      if (spec.path && !allPaths.has(spec.path)) {
        const note = put(detail,"p","Указанный в ссылке путь отсутствует в загруженном реестре: " + spec.path,{class:"file-restricted"});
        detail.prepend(note);
      }
    }
    const edited = () => {
      if (location.hash.startsWith("#diff/")) replaceHash("#diff");
      buildList();
    };
    rows.addEventListener("keydown",ev => {
      if (!ev.target.classList.contains("file-result")) return;
      const i = filterList.findIndex(entry => entry.file === selected);
      const next = {ArrowDown:i+1,ArrowUp:i-1,Home:0,End:filterList.length-1}[ev.key];
      if (next === undefined) return;
      ev.preventDefault();
      const f = filterList[Math.min(filterList.length-1,Math.max(0,next))]?.file;
      if (!f) return;
      choose(f,true);
      chosenButtons.get(f.path)?.focus();
    });
    search.addEventListener("input",edited);
    full.addEventListener("change",edited);
    for (const s of Object.values(filters)) s.addEventListener("change",edited);
    reset.addEventListener("click",() => { clear(); edited(); search.focus(); });

    function drawDetail() {
      detail.replaceChildren();
      if (!selected) {
        put(detail,"p","Выберите файл из списка.",{class:"empty-message"});
        return;
      }
      const f = selected;
      const hdr = put(detail,"header",null,{class:"file-detail-head"});
      put(hdr,"h2",f.path,{class:"file-title",dir:"ltr"});
      if (f.old_path && f.old_path !== f.path) put(hdr,"p","Прежний путь: "+f.old_path,{class:"file-old-name",dir:"auto"});
      const tags = put(hdr,"div",null,{class:"file-tags"});
      const status = statusOf(f);
      put(tags,"span",(statusNames[status] || str(f.status) || status) + (f.status_code ? " · " + f.status_code : ""),{class:"tag"});
      put(tags,"span",atlas.subsystem(f.subsystem || "other"),{class:"tag"});
      put(tags,"span",stageNames[f.stage] || atlas.stage(f.stage),{class:"tag"});
      put(tags,"span","+" + num(f.additions),{class:"tag positive","aria-label":"Добавлено строк: " + num(f.additions)});
      put(tags,"span","−" + num(f.deletions),{class:"tag negative","aria-label":"Удалено строк: " + num(f.deletions)});
      for (const bug of list(f.linked_global_bug)) put(tags,"span",atlas.bug(bug),{class:"tag"});
      put(tags,"a","Ссылка на файл",{class:"tag",href:atlas.fileLink(f.path)});

      const notes = put(detail,"div",null,{class:"file-notes"});
      for (const [label,value] of [
        ["Что было",f.old_hack_or_bug],["Что изменилось",f.new_technology_or_fix]
      ]) {
        const cell = put(notes,"div",null);
        put(cell,"h3",label);
        put(cell,"p",str(value) || "Описание не приложено.",{dir:"auto"});
      }
      const related = put(detail,"div",null,{class:"diff-related"});
      for (const [label,data,links] of [["Изменённые символы",f.changed_symbols,false],["Связанные проверки",f.linked_tests,true]]) {
        const values = list(data);
        const group = put(related,"details",null,{open:""});
        put(group,"summary",label + " · " + num(values.length));
        const chips = put(group,"div",null,{class:"diff-chips"});
        if (!values.length) put(chips,"span","Не указаны в манифесте.",{class:"muted fine"});
        for (const raw of values) {
          const value = str(raw);
          if (links && allPaths.has(value)) put(chips,"a",value,{class:"tag",href:atlas.fileLink(value)});
          else put(chips,"code",value,{class:"tag",dir:"auto"});
        }
      }

      const ledger = list(f.symbol_ledger);
      if (ledger.length) {
        const ledgerDetails = put(related,"details",null);
        put(ledgerDetails,"summary","Диапазоны изменённых символов · " + num(ledger.length));
        const scroll = put(ledgerDetails,"div",null,{class:"diff-scroll",tabindex:"0","aria-label":"Диапазоны строк по символам"});
        const table = put(scroll,"table",null,{class:"symbol-ledger"});
        const tr = put(put(table,"thead",null),"tr",null);
        for (const name of ["Символ","Вид","Строки: было","Строки: стало"]) put(tr,"th",name,{scope:"col"});
        const body = put(table,"tbody",null);
        const ranges = points => list(points).map(range => Array.isArray(range) ?
          (range[0] === range[1] ? range[0] : range[0] + "–" + range[1]) : str(range)).join(", ") || "—";
        for (const item of ledger) {
          const line = put(body,"tr",null);
          for (const value of [item.name,item.kind,ranges(item.old),ranges(item.new)]) put(line,"td",value || "—");
        }
      }
      const gitMeta = Object.entries({
        old_path:f.old_path,new_path:f.new_path,old_mode:f.old_mode,new_mode:f.new_mode,
        old_blob:f.old_blob,new_blob:f.new_blob,status:f.status,status_code:f.status_code,
        content_mode:f.content_mode,summary_evidence:f.summary_evidence
      }).filter(([,v])=>v !== undefined);
      if (gitMeta.length) {
        const gitDetails = put(related,"details",null);
        put(gitDetails,"summary","Метаданные Git и происхождение описания");
        const meta = put(gitDetails,"dl",null,{class:"file-meta"});
        for (const [label,value] of gitMeta) { put(meta,"dt",label); put(meta,"dd",str(value) || "—"); }
      }

      if (f.content_mode === "redacted" || f.redacted === true) {
        put(detail,"p","Содержимое этой записи ограничено. Путь, этап, статус и счётчики учтены; отсутствующие строки не заменены вымышленным diff.",{class:"file-restricted"});
        return;
      }
      const hunks = list(f.diff_hunks);
      if (!hunks.length) {
        put(detail,"p",f.content_mode === "metadata_only" ?
          "Текстового фрагмента нет: смотрите метаданные файла. У операций переименования без правок и бинарных изменений текстового diff может не быть." :
          "Манифест не содержит строк для этого файла.",{class:"empty-message"});
        return;
      }

      const toolbar = put(detail,"div",null,{class:"diff-tools"});
      put(toolbar,"h3","Фрагменты diff · "+num(hunks.length));
      const modes = put(toolbar,"div",null,{class:"toggle-group",role:"group","aria-label":"Представление diff"});
      const unified = put(modes,"button","Единый",{type:"button"});
      const split = put(modes,"button","До / после",{type:"button"});
      const legend = put(detail,"p",null,{class:"diff-legend"});
      put(legend,"span","− удалено",{class:"delete"});
      put(legend,"span","+ добавлено",{class:"add"});
      put(legend,"span","Пробелы и пустые строки сохранены.");
      const codeArea = put(detail,"div",null);
      const raw = put(detail,"details",null,{class:"diff-raw"});
      put(raw,"summary","Дифф как буквальный текст");
      raw.addEventListener("toggle",() => {
        if (!raw.open || raw.querySelector("pre")) return;
        const content = hunks.map(h => str(h.header) + "\n" + list(h.lines).map(l => (glyph[l.kind] ?? "") + str(l.text)).join("\n")).join("\n");
        put(raw,"pre",content,{tabindex:"0",dir:"ltr","aria-label":"Буквальный diff"});
      });

      function drawCode() {
        codeArea.replaceChildren();
        unified.setAttribute("aria-pressed",layout === "unified" ? "true" : "false");
        split.setAttribute("aria-pressed",layout === "split" ? "true" : "false");
        hunks.forEach((h,i) => {
          const block = put(codeArea,"section",null,{class:"diff-hunk","aria-labelledby":"diff-hunk-"+i});
          put(block,"header",h.header || "Фрагмент " + (i+1),{id:"diff-hunk-"+i,dir:"ltr"});
          const lines = list(h.lines);
          const scroll = put(block,"div",null,{class:"diff-scroll",tabindex:"0","aria-label":"Строки фрагмента " + (i+1)});
          if (!lines.length) put(scroll,"p","В этом фрагменте нет текстовых строк.",{class:"empty-message"});
          else if (layout === "split") drawSplit(put,scroll,lines);
          else {
            const col = put(scroll,"div",null,{class:"diff-lines diff-wrap",dir:"ltr"});
            for (const line of lines) drawLine(put,col,line,null);
          }
        });
      }
      unified.addEventListener("click",() => { if (layout !== "unified") { layout="unified"; drawCode(); } });
      split.addEventListener("click",() => { if (layout !== "split") { layout="split"; drawCode(); } });
      drawCode();
    }
    buildList();
    atlas.bindExplorer(apply);
  };

  function drawLine(put,into,line,side) {
    const kind = line && Object.hasOwn(glyph,line.kind) ? line.kind : line ? "note" : "empty";
    const row = put(into,"div",null,{class:"diff-line "+kind,dir:"ltr"});
    for (const label of (side ? [side] : ["old","new"])) {
      const n = line?.[label + "_line"];
      put(row,"span",Number.isInteger(n) ? n : "",{class:"line-num"});
    }
    put(row,"span",glyph[kind] ?? "",{class:"line-sign"});
    // Newline/whitespace and XML/HTML examples are literal source; no parsing as markup.
    put(row,"code",line == null ? "" : str(line.text),{class:"line-source"});
  }
  function drawSplit(put,into,lines) {
    const table = put(into,"table",null,{class:"diff-lines diff-split diff-wrap",dir:"ltr","aria-label":"Фрагмент до и после"});
    const tr = put(put(table,"thead",null),"tr",null);
    put(tr,"th","Было",{scope:"col"}); put(tr,"th","Стало",{scope:"col"});
    const body = put(table,"tbody",null);
    let holdOld = [], holdNew = [];
    function pair(left,right) {
      const row = put(body,"tr",null);
      drawLine(put,put(row,"td",null),left,"old");
      drawLine(put,put(row,"td",null),right,"new");
    }
    function flush() {
      for (let i=0;i<Math.max(holdOld.length,holdNew.length);i++) pair(holdOld[i],holdNew[i]);
      holdOld = []; holdNew = [];
    }
    for (const line of lines) {
      if (line.kind === "delete") { holdOld.push(line); continue; }
      if (line.kind === "add") { holdNew.push(line); continue; }
      flush();
      if (line.kind === "context") pair(line,line);
      else {
        const note = put(put(body,"tr",null),"td",null,{colspan:"2"});
        drawLine(put,note,line,"new");
      }
    }
    flush();
  }
})();
