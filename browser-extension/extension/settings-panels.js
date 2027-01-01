/* 只写发生变化的一项。设置中心、快捷栏和播放器使用相同的存储键。 */
(() => {
  'use strict';
  const icon=FTSettingsNav.icon;
  const scenes={
    page:['网页与划词','page'],input:['输入框翻译','pen'],video:['视频字幕','captions']
  };
  const siteNames={y:'YouTube',b:'哔哩哔哩',t:'TikTok'};
  const choices={
    theme:[['system','跟随系统','system'],['light','浅色','sun'],['dark','深色','moon']],
    scope:[['main','正文优先','article'],['all','整页翻译','whole']],
    videoDisplay:[['dual','双语','dual'],['target','仅译文','translation'],['source','仅原文','original']]
  };
  const dialog=$('confirmSetting');
  let state,current,writing=false,loading=false,dirty=true,sequence=0;
  const preferences=()=>['general','services','video'].includes(current);
  const languages=(prefs,scene)=>scene==='video'?prefs.videoLanguages:prefs.pageLanguages;
  function confirm(title,detail,action,remove=false){
    if(dialog.open)return Promise.resolve(false);
    $('confirmTitle').textContent=title;
    $('confirmDetail').textContent=detail;
    $('applySetting').textContent=action;
    $('applySetting').classList.toggle('remove',remove);
    dialog.returnValue='cancel';
    return new Promise(resolve=>{
      dialog.addEventListener('close',()=>resolve(dialog.returnValue==='apply'),{once:true});
      dialog.showModal();
    });
  }
  function feedback(message='',error=''){
    $('localStatus').hidden=!preferences()||!!error;
    $('localStatus').textContent=message||'自动保存到此浏览器';
    $('settingError').hidden=!error;
    $('settingError').querySelector('span').textContent=error;
  }
  function providerRows(){
    for(const [field,[label,mark]] of Object.entries(scenes)){
      const row=document.createElement('div');
      row.className='pref-row';
      row.innerHTML='<div class="provider-name">'+icon(mark)+'<div class="pref-label"><h3>'+label+'</h3>'+
        '<p></p></div></div><div class="choice-strip" role="group"></div>';
      const strip=row.querySelector('.choice-strip');
      strip.setAttribute('aria-label',label);
      strip.dataset.choice=field;
      choices[field]=FTServices.choices(field).map(({id})=>[id,{microsoft:'微软',google:'谷歌',ft:'FT 官方'}[id],id]);
      $('providerChoices').append(row);
    }
  }
  function fillChoices(group){
    const field=group.dataset.choice;
    for(const [id,label,mark] of choices[field]||[]){
      const button=document.createElement('button');
      button.type='button';button.dataset.pick=id;
      button.innerHTML=mark==='ft'?'<img src="icon-32.png" alt="">':icon(mark);
      button.append(label);
      group.append(button);
    }
    group.onclick=async event=>{
      const button=event.target.closest('button');
      if(!button||writing||!state||button.getAttribute('aria-pressed')==='true')return;
      const value=button.dataset.pick;
      if(field==='display'||field==='scope'){
        return save('reading',{...state.prefs.reading,[field]:value});
      }
      const previous=state.prefs[field];
      if(value==='ft'&&!await confirm('为'+scenes[field][0]+'启用 FT 官方翻译？',
        '待翻译的文字会发送给 Fast Translation，翻译时消耗与客户端共享的额度。切换服务本身不会扣除额度。','启用 FT'))return;
      return save(field,value,previous);
    };
  }
  function fillLanguages(group){
    const [from,to]=group.querySelectorAll('select');
    const video=group.dataset.languages==='video';
    const field=video?'videoLanguages':'pageLanguages';
    from.add(new Option('自动识别','auto'));
    if(video)to.add(new Option('按原字幕选择',''));
    for(const [select,role] of [[from,'source'],[to,'target']]){
      for(const [code,entry] of FTCore.languageOptions(undefined,role))
        if(code!=='auto')select.add(new Option(entry.label,code));
      FTLanguagePicker.attach(select);
    }
    from.onchange=to.onchange=event=>{
      const prior=state.prefs[field];
      let source=from.value,target=to.value;
      if(source===target){
        if(event.target===from)target=prior.source==='auto'?FTCore.defaultTarget(source):prior.source;
        else source=prior.target||FTCore.defaultTarget(target);
      }
      void save(field,target?{source,target}:{source});
    };
    group.querySelector(':scope > button').onclick=()=>void save(field,{source:to.value,target:from.value});
  }
  function showLanguages(group,prefs){
    const scene=group.dataset.languages;
    const fields=scene==='video'?['video']:['page','input'];
    const {source,target}=languages(prefs,scene);
    const [from,to]=group.querySelectorAll('select');
    for(const [select,role,selected] of [[from,'source',source],[to,'target',target||'']]){
      for(const item of select.options){
        const valid=!item.value||fields.some(field=>FTCore.supportsLanguage(prefs[field],item.value,role));
        item.disabled=!valid;
        item.hidden=!valid&&item.value!==selected;
      }
      select.value=selected;
    }
    const swap=group.querySelector(':scope > button');
    swap.disabled=source==='auto'||!target||!fields.some(k=>FTCore.supportsPair(prefs[k],target,source));
    swap.title=swap.disabled?'请先选择具体的原文和译文语言':'交换语言';
    const blocked=fields.filter(k=>!FTCore.supportsPair(prefs[k],source,target));
    const hint=$(scene+'LanguageHint');
    hint.hidden=!blocked.length;
    hint.textContent=blocked.map(k=>scenes[k][0]+'使用'+FTServices.resolve(k,prefs[k]).name).join('，')+
      (source==='auto'?'，请手动选择支持的原文语言。':'，请调整语言或更换服务。');
  }
  function renderProviders(prefs){
    for(const strip of $('providerChoices').querySelectorAll('[data-choice]')){
      const scene=strip.dataset.choice;
      const {source,target}=languages(prefs,scene);
      const note=strip.closest('.pref-row').querySelector('p');
      note.textContent=prefs[scene]==='ft'?'消耗共享额度':'直连服务，不扣 FT 额度';
      if(!FTCore.supportsPair(prefs[scene],source,target)){
        const link=document.createElement('a');
        link.textContent='调整'+(scene==='video'?'字幕':'网页')+'语言';
        link.href=scene==='video'?'#video':'#general';
        note.replaceChildren('当前语言不受支持，',link);
      }
    }
    $('captionService').textContent=FTServices.resolve('video',prefs.video).name;
  }
  function renderSites(sites){
    const box=$('autoVideoSites');
    box.replaceChildren();
    if(!sites.length){
      box.innerHTML='<div class="pref-empty">'+icon('captions')+'<strong>暂未授权任何网站</strong>'+
        '打开视频后，在快捷栏中开启字幕翻译并选择允许该网站自动翻译。</div>';
    }
    for(const {site,revision,provider} of sites){
      const row=document.createElement('div');
      row.className='pref-row';
      row.innerHTML='<div class="pref-label"><h3></h3><p></p></div><button type="button">取消授权</button>';
      row.querySelector('h3').textContent=siteNames[site];
      row.querySelector('p').textContent=FTServices.resolve('video',provider).name;
      const remove=row.querySelector('button');
      remove.setAttribute('aria-label','取消'+siteNames[site]+'的自动翻译授权');
      remove.onclick=async()=>{
        if(await confirm('取消 '+siteNames[site]+' 的授权？',
          '这会停止由该授权自动开启的字幕翻译。你仍可在视频页手动开启。','取消授权',true))
          await write('settings-revoke',{site,revision});
      };
      box.append(row);
    }
  }
  function render(next){
    const {summary,prefs}=next;
    $('accountInitial').textContent=Array.from(summary.name)[0].toUpperCase();
    $('accountLabel').textContent=summary.name;
    $('memberPlan').textContent=FTAccountUI.planName(summary.plan)+' · 与客户端共享额度';
    for(const group of document.querySelectorAll('[data-choice]')){
      const field=group.dataset.choice;
      const value=Object.hasOwn(prefs.reading,field)?prefs.reading[field]:prefs[field];
      for(const button of group.querySelectorAll('button')){
        button.setAttribute('aria-pressed',String(button.dataset.pick===value));
      }
    }
    for(const group of document.querySelectorAll('.setting-languages')){
      const scene=group.dataset.languages;
      const previous=state?.prefs;
      const fields=scene==='video'?['video']:['page','input'];
      // 换栏目或仅更新账号摘要时，不遍历数百个语言选项。写入被拒绝时恢复表单。
      if(!previous||next===state||fields.some(k=>previous[k]!==prefs[k])||
         JSON.stringify(languages(previous,scene))!==JSON.stringify(languages(prefs,scene)))showLanguages(group,prefs);
    }
    renderProviders(prefs);
    if(!state||JSON.stringify(state.sites)!==JSON.stringify(next.sites))renderSites(next.sites);
    state=next;
    for(const id of ['general','services','video'])$(id).inert=false;
  }
  async function refresh(){
    dirty=true;
    if(writing||loading||!preferences())return;
    dirty=false;loading=true;
    const request=sequence;
    const result=await send('settings-state').catch(()=>null);
    loading=false;
    if(request===sequence){
      if(!result?.ok){
        dirty=true;
        if(preferences())feedback('','未能读取偏好，请重试。');
        return;
      }
      if(!state||JSON.stringify(state)!==JSON.stringify(result))render(result);
    }
    if(dirty)void refresh();
  }
  const controls='[data-choice] > button,.setting-languages > :is(button,select),#autoVideoSites button';
  async function write(op,data){
    if(writing||!state)return;
    writing=true;sequence++;
    const focus=document.activeElement;
    const locked=[...document.querySelectorAll(controls)].filter(control=>!control.disabled);
    for(const control of locked)control.disabled=true;
    feedback('正在保存…');
    const result=await send(op,data).catch(()=>null);
    for(const control of locked)control.disabled=false;
    writing=false;
    if(result?.ok){
      render(result);feedback('已保存到此浏览器');
    }else{
      render(state);dirty=true;
      feedback('',result?.error==='stale'?'其他窗口已修改这项设置。已保留最新值，请核对后重试。':'未能保存这项设置，请重新加载后重试。');
    }
    if(locked.includes(focus)&&document.activeElement===document.body&&focus.offsetWidth)focus.focus({preventScroll:true});
    if(dirty)await refresh();
  }
  function save(field,value,previous=state.prefs[field]){
    if(writing)return;
    return write('settings-save',{field,value,previous,confirmCharge:value==='ft'});
  }
  function open(id){
    current=id;
    feedback(writing?'正在保存…':'');
    if(preferences()&&dirty&&!loading)void refresh();
    FTSettingsSaved.open(id==='saved',confirm);
  }
  for(const id of ['general','services','video'])$(id).inert=true;
  providerRows();
  for(const group of document.querySelectorAll('[data-choice]'))fillChoices(group);
  for(const group of document.querySelectorAll('.setting-languages'))fillLanguages(group);
  $('loadSettings').onclick=()=>{feedback();void refresh();};
  chrome.storage.onChanged.addListener((changes,area)=>{
    // 外观和语向来自快捷栏，字幕设置还可以从播放器修改。
    const watched=[FTServices.key,FTServices.readingKey,'ftPageLanguages','ftVideoLanguages','ftPopupVideoDisplay'];
    const account=changes.ftAccount;
    const profileChanged=area==='session'&&account&&['displayName','email','plan'].some(
      k=>account.oldValue?.account?.[k]!==account.newValue?.account?.[k]);
    if(profileChanged||area==='local'&&Object.keys(changes).some(k=>watched.includes(k)||k.startsWith('ftVideoAuto.')))void refresh();
  });
  chrome.commands.getAll().then(list=>{
    const command=list.find(item=>item.name==='_execute_action');
    if(command)$('openKeyboard').textContent=command.shortcut?.replaceAll('+',' + ')||'未设置';
  }).catch(()=>{});
  if(navigator.platform.startsWith('Mac'))$('searchKeyboard').textContent='⌘ + K';
  globalThis.FTSettingsPanels=Object.freeze({open});
})();
