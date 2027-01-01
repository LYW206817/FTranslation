/* 仅在打开「我的收藏」时读取当前账号的本机条目。搜索词不写入地址或存储。 */
const FTSettingsSaved=(()=>{
  'use strict';
  const search=$('savedSearch'),list=$('savedRows'),notice=$('savedPlaceholder');
  const size=20;
  let rows=[],shown=size,active=false,revision=0,confirm;
  let cached=false,loading=false,expiry;
  function placeholder(title,detail){
    notice.hidden=false;
    notice.innerHTML=FTSettingsNav.icon('bookmark')+'<strong></strong>';
    notice.querySelector('strong').textContent=title;
    notice.append(detail);
  }
  function item(row){
    const li=document.createElement('li');
    const meta=document.createElement('div');
    meta.className='saved-meta';
    const remove=document.createElement('button');
    remove.type='button';
    remove.innerHTML=FTSettingsNav.icon('delete')+'移除';
    remove.onclick=async()=>{
      if(!await confirm('从本机收藏移除？','移除后将无法从收藏中恢复这条译文。','移除',true)||!active)return;
      remove.disabled=true;
      const before=revision;
      const response=await send('reading-remove',{key:row.key}).catch(()=>null);
      if(!active)return;
      if(!response?.ok){
        remove.disabled=false;
        placeholder('未能移除收藏','请稍后重试。');
      }else if(before===revision)invalidate();
    };
    const from=FTCore.languageLabel(row.source)||'原文';
    const to=FTCore.languageLabel(row.target)||'译文';
    meta.append(from+' → '+to,remove);
    li.append(meta);
    for(const text of [row.text,row.translation]){
      const p=document.createElement('p');
      p.dir='auto';p.textContent=text;
      li.append(p);
    }
    return li;
  }
  function show(){
    const q=search.value.toLowerCase().trim();
    const results=q?rows.filter(r=>[r.text,r.translation].some(s=>s.toLowerCase().includes(q))):rows;
    $('savedCount').textContent=q?results.length+' / '+rows.length+' 条':rows.length+' 条收藏';
    list.replaceChildren(...results.slice(0,shown).map(item));
    $('moreSaved').hidden=shown>=results.length;
    notice.hidden=true;
    if(!rows.length)placeholder('还没有收藏','在划词或输入框翻译的结果卡上点击收藏，即可在这里查看。');
    else if(!results.length)placeholder('没有匹配的收藏','请换个关键词试试。');
  }
  async function refresh(){
    if(loading)return;
    loading=true;
    const request=revision;
    const result=await send('reading-list').catch(()=>null);
    loading=false;
    if(request!==revision){
      if(active)void refresh();
      return;
    }
    if(!result?.ok){
      if(!active)return;
      search.disabled=true;
      rows=[];list.replaceChildren();$('savedCount').textContent='';$('moreSaved').hidden=true;
      if(result?.error==='private')placeholder('隐身窗口不可用','请在普通窗口查看本机收藏。');
      else placeholder('无法读取本机收藏','请刷新后重试。');
      return;
    }
    rows=result.rows;
    cached=true;
    if(active){search.disabled=false;show();}
  }
  function invalidate(){
    revision++;cached=false;
    if(active)void refresh();
    else rows=[];
  }
  function open(visible,ask){
    if(active===visible)return;
    active=visible;confirm=ask;
    clearTimeout(expiry);
    if(visible){
      search.disabled=!cached;
      if(cached)show();
      else void refresh();
      return;
    }
    // 从页面移除正文和搜索词。仅在当前登录的内存里短暂保留数据，供快速切回。
    expiry=setTimeout(invalidate,20000);
    shown=size;
    search.value='';list.replaceChildren();
    notice.hidden=true;$('moreSaved').hidden=true;$('savedCount').textContent='';
  }
  search.oninput=()=>{shown=size;show();};
  $('moreSaved').onclick=()=>{shown+=size;show();};
  chrome.storage.onChanged.addListener((changes,area)=>{
    if(area==='local'&&Object.keys(changes).some(k=>k.startsWith('ftReadingSaved.')))invalidate();
  });
  return Object.freeze({open});
})();
