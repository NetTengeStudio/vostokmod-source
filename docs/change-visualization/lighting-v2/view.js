"use strict";
(()=>{
 const d=window.LightingV2Measured,sel=document.getElementById("cases"),w=document.getElementById("wipe"),$=id=>document.getElementById(id);
 if(!d){$("name").textContent="Файл измерений не найден";return;}
 for(const [i,p] of d.pairs.entries()){const o=document.createElement("option");o.value=i;o.textContent=p.title;sel.append(o);}
 function wipe(){const x=Math.max(0,Math.min(100,Number(w.value)));$("pct").textContent=x+"%";$("seam").style.left=x+"%";$("b").style.clipPath="inset(0 0 0 "+x+"%)";}
 function render(){const p=d.pairs[Number(sel.value)];$("a").src="plates/"+p.a;$("b").src="plates/"+p.b;$("a").alt=p.left;$("b").alt=p.right;$("rawA").href=$("a").src;$("rawB").href=$("b").src;$("capA").textContent="A · "+p.left;$("capB").textContent="B · "+p.right;$("name").textContent=p.title;$("context").textContent=p.context;$("readout").textContent=p.metric;wipe();}
 $("scale").addEventListener("change",()=>{$("viewer").dataset.scale=$("scale").value;});
 $("a").addEventListener("load",()=>{$("dims").textContent=$("a").naturalWidth+" × "+$("a").naturalHeight+" · исходный растр";});
 sel.addEventListener("change",render);w.addEventListener("input",wipe);
 for(const [f,label] of d.stages){let li=document.createElement("li"),a=document.createElement("a");a.href="plates/"+f;a.textContent=label;li.append(a);$("stages").append(li);}
 $("stamp").textContent="Рендер: "+d.renderer+" · Срез измеренных шейдеров: "+d.shader_set.slice(0,12)+". Штатный контраст: "+d.default_optical_gate+". Это перевод HLSL, не MGFX v8; игра и GPU-тайминги не подтверждены.";
 render();
})();
