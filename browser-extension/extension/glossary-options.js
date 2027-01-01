/* 弹窗和独立设置页使用同一套译法编辑器。仅保存时写入已有的本机术语库。 */
(() => {
  'use strict';
  const root=document.getElementById('glossary');
  const compact=document.body.dataset.surface==='popup';
  const $=id=>document.getElementById(id);
  const send=(op,data={})=>chrome.runtime.sendMessage({op,generation:FTToolSession.generation,...data});
  // 模板只包含本地结构，词条及提示一律使用 value 或 textContent。
  root.innerHTML=`
    <p class="tool-lead" id="glossaryHelp">翻译网页或划词时，自动匹配句中的术语。</p>
    <div class="term-settings">
      <select aria-label="翻译方向" id="glossarySource" disabled>
        <option value="en">英语 → 简体中文</option><option value="zh">简体中文 → 英语</option>
      </select>
      <label class="switch-label" id="enabledLabel" hidden>启用<input id="glossaryEnabled" type="checkbox" role="switch"></label>
    </div>
    <div id="termEditor" hidden>
      <form id="termForm" autocomplete="off">
        <div class="pair-fields">
          <label>原文<input id="termText" required maxlength="120" spellcheck="false" placeholder="cold start"></label>
          <svg aria-hidden="true" class="ticon"><use href="tool-icons.svg#arrow"/></svg>
          <label>译文<input id="termTarget" required maxlength="120" spellcheck="false" placeholder="冷启动"></label>
        </div>
        <div class="form-actions">
          <button type="button" class="plain" id="termCancel" hidden>取消编辑</button>
          <button type="submit" class="commit" id="termSave">添加并启用</button>
        </div>
      </form>
    </div>
    <form id="glossaryForm" hidden autocomplete="off">
      <label for="glossaryEntries">每行一条，用 =&gt; 分隔原文和译文</label>
      <textarea id="glossaryEntries" rows="7" maxlength="25000" spellcheck="false" aria-describedby="glossaryLimit"></textarea>
      <p id="glossaryLimit">每个方向最多 100 条，原文和译文各限 120 个字符。</p>
      <div class="form-actions">
        <button id="glossaryClear" class="plain" type="button">清空内容</button>
        <button id="bulkCancel" type="button" class="plain">取消</button>
        <button id="glossarySave" type="submit" class="commit">保存译法</button>
      </div>
    </form>
    <p id="glossaryStatus" role="status"></p>
    <section class="saved-terms" id="savedTerms" hidden>
      <div class="pair-toolbar">
        <h3 id="termCount"></h3>
        <button type="button" id="bulkEdit" class="text-button">批量编辑</button>
      </div>
      <ul id="termRows"></ul>
      <p id="termEmpty">添加后会保存在这台设备上。</p>
    </section>
    <p class="tool-footnote">英文区分大小写，长词优先。修改后请重新翻译。</p>`;
  const source=$('glossarySource'),enabled=$('glossaryEnabled'),from=$('termText'),to=$('termTarget');
  const raw=$('glossaryEntries'),list=$('termRows'),drafts=new Map();
  let profiles,current,busy=false,loading=null;
  const text=entries=>entries.map(([a,b])=>a+' => '+b).join('\n');
  const profile=()=>profiles[current];
  const draft=()=>drafts.get(current);
  const status=(message='',error=false)=>{
    const label=$('glossaryStatus');
    label.textContent=message;
    label.className=error?'error':'saved';
  };
  function initial(){
    const p=profile();
    return {from:'',to:'',editing:-1,removing:-1,bulk:false,raw:text(p.entries),enabled:p.enabled};
  }
  function pending(){
    if(busy)return current;
    for(const [key,d] of drafts){
      if(d.from||d.to||d.editing>=0||d.bulk&&(d.raw!==text(profiles[key].entries)||d.enabled!==profiles[key].enabled))return key;
    }
    return '';
  }
  function action(label,icon,run){
    const button=document.createElement('button');
    button.type='button';
    button.className='plain';
    if(icon){
      button.setAttribute('aria-label',label);
      button.title=label;
      const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
      const use=document.createElementNS(svg.namespaceURI,'use');
      svg.classList.add('ticon');
      svg.setAttribute('aria-hidden','true');
      use.setAttribute('href','tool-icons.svg#'+icon);
      svg.append(use);button.append(svg);
    }else button.textContent=label;
    button.onclick=run;
    return button;
  }
  function renderRows(){
    const rows=profile().entries;
    const d=draft();
    $('termCount').textContent='已保存 '+rows.length+' 条';
    $('termEmpty').hidden=!!rows.length;
    list.replaceChildren();
    rows.forEach(([term,target],index)=>{
      const li=document.createElement('li');
      const a=document.createElement('span'),b=document.createElement('span');
      a.textContent=term;b.textContent=target;
      li.append(a,b);
      if(d.removing===index){
        const remove=action('删除','',()=>{
          const rest=rows.filter((_,i)=>i!==index);
          void save(text(rest),profile().enabled,'已删除这条译法。');
        });
        remove.classList.add('remove');
        li.append(action('取消','',()=>{d.removing=-1;renderRows();}),remove);
      }else{
        li.append(action('编辑 '+term,'pen',()=>{
          if(d.editing===index){from.focus();return;}
          if(d.from||d.to||d.editing>=0){status('请先保存或取消正在编辑的译法。',true);return;}
          Object.assign(d,{from:term,to:target,editing:index,removing:-1});
          fill();from.focus();
        }),action('删除 '+term,'delete',()=>{
          if(d.from||d.to){status('请先保存或取消正在编辑的译法。',true);return;}
          d.removing=index;renderRows();list.children[index].querySelector('button').focus();
        }));
      }
      list.append(li);
    });
  }
  function fields(){
    const d=draft();
    $('termCancel').hidden=!d.from&&!d.to&&d.editing<0;
    $('termSave').textContent=d.editing>=0?'保存修改':!profile().entries.length?'添加并启用':'添加译法';
  }
  function fill(){
    if(!drafts.has(current))drafts.set(current,initial());
    const d=draft(),en=current==='en';
    source.value=current;
    enabled.checked=d.enabled;
    $('enabledLabel').hidden=!profile().entries.length&&!d.bulk;
    from.placeholder=en?'cold start':'冷启动';
    to.placeholder=en?'冷启动':'cold start';
    raw.placeholder=from.placeholder+' => '+to.placeholder;
    from.value=d.from;to.value=d.to;raw.value=d.raw;
    $('termEditor').hidden=$('savedTerms').hidden=d.bulk;
    $('glossaryForm').hidden=!d.bulk;
    fields();renderRows();status();
  }
  function reset(){
    drafts.delete(current);
    fill();
  }
  async function save(value,active,message){
    if(busy)return;
    const parsed=FTGlossary.parse(current,value);
    if(parsed.error){
      status(parsed.line?'请检查第 '+parsed.line+' 行的语向、格式、重复术语或条数。':'术语内容超出限制。',true);
      return;
    }
    busy=root.inert=true;
    status('正在保存…');
    try{
      const result=await send('glossary-save',{source:current,text:value,enabled:active,version:profile().version});
      if(!result?.ok){
        status(result?.error==='stale'?'译法已在其他页面修改。请重新打开后再试。':'暂时无法保存，请重试。',true);
        if(!draft().bulk)enabled.checked=profile().enabled;
        return;
      }
      profiles[current]=result.profile;
      reset();
      status(message);
    }catch{
      if(!draft().bulk)enabled.checked=profile().enabled;
      status('扩展连接中断，请重新打开设置。',true);
    }finally{busy=root.inert=false;}
  }
  source.onchange=()=>{current=source.value;fill();};
  from.oninput=to.oninput=()=>{
    const remove=draft().removing;
    Object.assign(draft(),{from:from.value,to:to.value,removing:-1});
    if(remove!==-1)renderRows();
    fields();status();
  };
  raw.oninput=()=>{draft().raw=raw.value;status();};
  enabled.onchange=()=>{
    if(draft().bulk){draft().enabled=enabled.checked;return;}
    if(draft().from||draft().to){
      enabled.checked=profile().enabled;
      status('请先保存或取消正在编辑的译法。',true);return;
    }
    void save(text(profile().entries),enabled.checked,enabled.checked?'已启用固定译法。':'已停用，保存的译法仍在。');
  };
  $('termCancel').onclick=()=>{reset();from.focus();};
  $('termForm').onsubmit=event=>{
    event.preventDefault();
    const a=FTCore.clean(from.value),b=FTCore.clean(to.value),d=draft(),p=profile();
    if(!a||!b||a.includes('=>')||FTGlossary.parse(current,a+' => '+b).error){
      status(current==='en'?'请填入完整的英文原文和译文。原文至少 2 个字符。':'请填入完整的中文原文和译文。原文至少 2 个字符。',true);return;
    }
    if(p.entries.some(([key],i)=>i!==d.editing&&key===a)){status('这条原文已有译法，请在下方编辑。',true);return;}
    if(p.entries.length>=100&&d.editing<0){status('已达 100 条上限，请先移除一条。',true);return;}
    const rows=p.entries.slice();
    if(d.editing>=0)rows[d.editing]=[a,b];
    else rows.unshift([a,b]);
    void save(text(rows),!p.entries.length||p.enabled,p.entries.length?'已保存译法。':'已保存并启用固定译法。');
  };
  $('bulkEdit').onclick=()=>{
    const d=draft();
    if(d.from||d.to){status('请先保存或取消正在编辑的译法。',true);return;}
    d.bulk=true;fill();raw.focus();
  };
  $('bulkCancel').onclick=()=>{reset();$('bulkEdit').focus();};
  $('glossaryClear').onclick=()=>{
    draft().raw=raw.value='';
    status('编辑框已清空，保存后删除当前语向的术语。');
    raw.focus();
  };
  $('glossaryForm').onsubmit=event=>{
    event.preventDefault();
    void save(raw.value,enabled.checked,'已保存当前语向的术语。');
  };
  async function load(preferred='en'){
    if(profiles||loading)return loading;
    loading=send('glossary-list').then(result=>{
      if(!result?.ok)throw Error();
      profiles=result.profiles;
      current=preferred==='zh'?'zh':'en';
      source.disabled=false;
      fill();
    }).catch(()=>status('暂时无法读取本机译法，请重新打开。',true))
      .finally(()=>{loading=null;});
    return loading;
  }
  globalThis.FTTerms={load,pending};
})();
