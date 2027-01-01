/* PDF 与图片共用阅读、定位和复制。文件、翻译授权与额度仍由 pdf-reader 管理。 */
function bindDivider(divider){
  const panes=divider.parentElement;
  let preferred=55;
  function resize(next=preferred){
    if(!divider.offsetWidth||!panes.clientWidth)return;
    const min=Math.max(35,Math.ceil(35000/panes.clientWidth));
    const max=Math.min(70,100-Math.ceil(37000/panes.clientWidth));
    const width=Math.max(min,Math.min(max,Math.round(next)));
    panes.style.setProperty('--split',width+'%');
    divider.setAttribute('aria-valuemin',min);
    divider.setAttribute('aria-valuemax',max);
    divider.setAttribute('aria-valuenow',width);
    divider.setAttribute('aria-valuetext',width+'%');
    return width;
  }
  divider.onpointerdown=event=>{
    if(event.button===0&&event.isPrimary)divider.setPointerCapture(event.pointerId);
  };
  divider.onpointermove=event=>{
    if(!divider.hasPointerCapture(event.pointerId))return;
    const left=panes.getBoundingClientRect().left+panes.clientLeft;
    preferred=resize(100*(event.clientX-left)/panes.clientWidth);
  };
  divider.ondblclick=()=>{preferred=55;resize();};
  divider.onkeydown=event=>{
    const current=Number(divider.getAttribute('aria-valuenow'));
    const next={ArrowLeft:current-2,ArrowRight:current+2,Home:0,End:100,Enter:55}[event.key];
    if(typeof next!=='number')return;
    event.preventDefault();
    preferred=resize(next);
  };
  new ResizeObserver(()=>resize()).observe(panes);
}

export function mountReader({imageMode,minimumConfidence,outline,setMode}){
  const el=id=>document.getElementById(id);
  const controls=el('controls'),canvas=el('raster'),paper=el('paper');
  const panes=controls.querySelector('.image-panes');
  const toggle=el('toggleOriginal'),scanTools=el('recognitionTools');
  bindDivider(el('imageDivider'));
  controls.dataset.reader=imageMode?'image':'pdf';
  el('fitWidth').hidden=imageMode;
  toggle.hidden=imageMode;
  if(imageMode){
    controls.setAttribute('aria-label','图片翻译');
    el('readerTitle').textContent='图片翻译';
    el('originalHeading').textContent='原图';
    el('changeFile').lastChild.textContent='更换图片';
    el('translate').textContent='翻译文字';
  }else{
    controls.querySelector('.image-original').setAttribute('aria-label','PDF 原版');
    controls.querySelector('.image-zoom').setAttribute('aria-label','原版缩放');
    el('imageStage').setAttribute('aria-label','PDF 原版，拖动可框选识别区域');
    el('raster').setAttribute('aria-label','当前页原版');
    controls.querySelector('.image-hint').append(scanTools);
  }
  function focusReading(enabled){
    panes.toggleAttribute('data-focus',enabled);
    toggle.setAttribute('aria-pressed',String(enabled));
    toggle.title=enabled?'恢复原版对照':'专注阅读';
    toggle.setAttribute('aria-label',toggle.title);
  }
  toggle.onclick=()=>focusReading(!panes.hasAttribute('data-focus'));
  const stage=el('imageStage'),preview=el('preview'),results=el('imageResults');
  const modes=controls.querySelector('.image-modes');
  const empty=el('imageEmpty'),copyText=el('copyText'),notice=el('copyNotice');
  const zoomLabel=el('zoomLevel');
  const compact=matchMedia(imageMode?'(max-width: 840px)':'(max-width: 1179px)');
  const official=el('provider').querySelector('option[value=ft]');
  const fullName=official.textContent;
  function labelService(){official.textContent=compact.matches?'FT 官方翻译':fullName;}
  compact.addEventListener('change',labelService);
  labelService();
  const touch=matchMedia('(any-pointer: coarse)');
  const touchSelect=el('touchSelect');
  let regionHint='';
  function setTouchSelect(enabled){
    stage.toggleAttribute('data-touch-select',enabled);
    touchSelect.setAttribute('aria-pressed',String(enabled));
    el('regionNote').textContent=touch.matches
      ?enabled?'拖动框选区域，再点「框选」可平移。':'滑动查看原图，点「框选」选择区域。'
      :regionHint;
  }
  touchSelect.onclick=()=>setTouchSelect(!stage.hasAttribute('data-touch-select'));
  touch.addEventListener('change',()=>setTouchSelect(false));
  const canCrop=event=>event.pointerType!=='touch'||stage.hasAttribute('data-touch-select');
  const number=index=>String(index+1).padStart(2,'0');
  let factor=1,unit=1,zoomMode=imageMode?'page':'width',lines=null,active=-1,blocks=[],noticeTimer;
  let sourceLang='',scanLines=false,lastTranslations=[],lastMode='',lastSource='';
  const low=line=>line.confidence<minimumConfidence;
  const icon='<svg class="ticon" aria-hidden="true"><use href="tool-icons.svg#copy"/></svg>';

  // PDF 的百分比以文档的物理尺寸为基准，画布可使用更高的分辨率。图片以实际像素为基准。
  function sizeImage(){
    if(!canvas.width||!canvas.height||!stage.clientWidth)return;
    const style=getComputedStyle(stage);
    const width=stage.clientWidth-parseFloat(style.paddingLeft)-parseFloat(style.paddingRight);
    const height=stage.clientHeight-parseFloat(style.paddingTop)-parseFloat(style.paddingBottom);
    const page=Math.max(.01,Math.min(width/canvas.width,height/canvas.height,2));
    const min=Math.min(page,unit*.25),max=Math.max(page,unit*4);
    factor=zoomMode==='page'?page:zoomMode==='width'?Math.max(min,Math.min(width/canvas.width,max)):
      Math.min(max,Math.max(min,zoomMode*unit));
    preview.style.width=canvas.width*factor+'px';
    zoomLabel.textContent=Math.max(1,Math.round(factor/unit*100))+'%';
    el('fitImage').setAttribute('aria-pressed',String(zoomMode==='page'));
    el('fitWidth').setAttribute('aria-pressed',String(zoomMode==='width'));
    el('zoomOut').disabled=factor<=min;
    el('zoomIn').disabled=factor>=max;
  }
  function ready(pageWidth){
    unit=pageWidth?pageWidth/canvas.width:1;
    el('previewState').hidden=true;
    for(const button of controls.querySelectorAll('.image-zoom button'))button.disabled=false;
    sizeImage();
    stage.scrollTo(0,0);
  }
  function center(box){
    if(!box||!canvas.width)return;
    const frame=stage.getBoundingClientRect(),image=canvas.getBoundingClientRect();
    const x=image.left+(box.x+box.width/2)*image.width/canvas.width;
    const y=image.top+(box.y+box.height/2)*image.height/canvas.height;
    stage.scrollBy(x-frame.left-frame.width/2,y-frame.top-frame.height/2);
  }
  function zoom(value){
    // 未定位段落时保持当前视野中心，避免放大长页时从开头突然跳到半页以后。
    const frame=stage.getBoundingClientRect(),image=canvas.getBoundingClientRect();
    const focus={x:(frame.left+frame.width/2-image.left)/factor,
      y:(frame.top+frame.height/2-image.top)/factor,width:0,height:0};
    zoomMode=value;
    sizeImage();
    if(value==='page')return;
    if(active>=0&&lines[active].width)center(lines[active]);
    else center(focus);
  }
  el('fitImage').onclick=()=>zoom('page');
  el('fitWidth').onclick=()=>zoom('width');
  el('zoomOut').onclick=()=>zoom(factor/unit/1.25);
  el('zoomIn').onclick=()=>zoom(factor/unit*1.25);
  zoomLabel.onclick=()=>zoom(1);
  new ResizeObserver(sizeImage).observe(stage);

  function show(index){
    const block=preview.hidden||!lines?.[index]?.width?null:lines[index];
    outline('lineBox',block);
    const marker=el('lineBox');
    if(!block)return;
    marker.dataset.number=number(index);
    marker.replaceChildren();
    for(const box of block.boxes||[block]){
      const span=document.createElement('span');
      span.style.left=100*(box.x-block.x)/block.width+'%';
      span.style.top=100*(box.y-block.y)/block.height+'%';
      span.style.width=100*box.width/block.width+'%';
      span.style.height=100*box.height/block.height+'%';
      marker.append(span);
    }
  }
  function select(index,fromImage=false){
    if(preview.hidden||!lines?.[index]?.width)return;
    if(panes.hasAttribute('data-focus')){
      focusReading(false);
      sizeImage();
    }
    const row=blocks[index];
    if(!row)return;
    blocks[active]?.removeAttribute('data-active');
    active=index;
    row.dataset.active='true';
    show(index);
    if(fromImage){
      if(row.closest('details'))row.closest('details').open=true;
      row.scrollIntoView({block:'nearest'});
    }else{
      center(lines[index]);
      if(narrow.matches)stage.scrollIntoView({block:'nearest'});
    }
  }
  const narrow=matchMedia('(max-width: 840px)');
  function locate(point){
    if(!lines)return;
    const pad=4/factor;
    const i=lines.findIndex(line=>(line.boxes||[line]).some(b=>point.x>=b.x-pad&&point.y>=b.y-pad&&
      point.x<=b.x+b.width+pad&&point.y<=b.y+b.height+pad));
    if(i!==-1)select(i,true);
  }
  async function copy(text,label){
    if(!text)return;
    let message;
    try{await navigator.clipboard.writeText(text);message='已复制'+label+'。';}
    catch{message='未能写入剪贴板，请选中文字后手动复制。';}
    if(controls.hidden)return;
    notice.textContent=message;
    notice.hidden=false;
    clearTimeout(noticeTimer);
    noticeTimer=setTimeout(()=>{notice.hidden=true;},2000);
  }
  modes.onclick=event=>{
    const choice=event.target.closest('button[data-mode]');
    if(!choice||choice.getAttribute('aria-pressed')==='true')return;
    setMode(choice.dataset.mode);
  };

  function entry(line,index,translation,mode,lang){
    const section=document.createElement('section');
    section.className='image-block';
    if(line.heading)section.classList.add('heading');
    if(index===active)section.dataset.active='true';
    const location=document.createElement('button');
    location.className='location';
    location.textContent=number(index);
    location.disabled=preview.hidden||!line.width;
    const name='定位第 '+(index+1)+(scanLines?' 行':' 段')+(low(line)?' · 低置信度':'');
    location.title=location.disabled?'本段没有可定位的文字位置':(imageMode?'在原图中':'在原版中')+name;
    location.setAttribute('aria-label',name);
    const body=document.createElement('div');
    body.className='image-text';
    const paragraph=(kind,text,language)=>{
      const p=document.createElement('p');
      p.dir='auto';p.lang=language;p.className=kind;p.textContent=text;
      body.append(p);
    };
    const translated=mode!=='source'&&!!translation;
    if(translated)paragraph('target',translation,lang);
    if(mode!=='target'||!translated)paragraph('source',line.text,sourceLang);
    const copyOne=document.createElement('button');
    copyOne.className='copy-one';
    copyOne.innerHTML=icon;
    copyOne.title=translated?'复制译文':'复制原文';
    copyOne.setAttribute('aria-label','复制第 '+(index+1)+' 段'+(translated?'译文':'原文'));
    copyOne.onclick=()=>copy(translated?translation:line.text,translated?'译文':'原文');
    location.onclick=()=>select(index);
    body.onclick=()=>{if(!panes.hasAttribute('data-focus')&&window.getSelection()?.isCollapsed)select(index);};
    section.onpointerenter=event=>{if(event.pointerType==='mouse')show(index);};
    section.onpointerleave=()=>show(active);
    section.append(location,body,copyOne);
    return section;
  }
  function render({items,translations,mode,lang,sourceLang:language,ocr,hasNative,error,previewPending,
    recognizing,translating,selected,locked,waiting}){
    sourceLang=language;
    scanLines=ocr&&!imageMode;
    const fresh=items!==lines;
    const received=translations.some(Boolean);
    const available=items?.length>0;
    const count=items?.filter(line=>!low(line)).length||0;
    const working=recognizing||translating;
    const copyTarget=received&&mode!=='source';
    const original=!preview.hidden;
    if(!original&&!imageMode){
      el('previewState').hidden=false;
      el('previewState').textContent=previewPending?'正在载入原版…':'原版暂时无法显示，可尝试其他页。';
    }
    el('imageSize').textContent=imageMode?canvas.width+' × '+canvas.height:'';
    el('serviceIcon').setAttribute('href','tool-icons.svg#'+(el('provider').value==='ft'?'translation':el('provider').value));
    el('fixedLanguage').hidden=!locked;
    el('recognize').hidden=working||!original;
    el('recognize').classList.toggle('commit',!available||!count||!!selected&&!ocr);
    el('recognize').textContent=ocr&&available?'重新识别':selected?'识别选区':imageMode?'识别整张图像':'识别整页';
    el('recognize').title='在本机识别'+(selected?'选区':imageMode?'图片':'本页')+'中的英语印刷体';
    if(!imageMode)el('translate').textContent=selected&&ocr?'翻译选区':'翻译本页';
    el('translate').hidden=working||!waiting;
    el('whole').hidden=!selected||working;
    el('nativeText').hidden=imageMode||!ocr||!hasNative||working;
    el('regionNote').hidden=!original;
    touchSelect.hidden=!original;
    regionHint=selected?'已框选局部，可重新拖动调整范围。':available?
      imageMode?'点击图中文字定位段落，拖动可框选识别区域。':
        ocr?'点击原版定位文字。':'点原文定位，拖动框选。':
      '拖动可框选识别区域。';
    setTouchSelect(stage.hasAttribute('data-touch-select'));
    const shared=el('provider').value==='ft';
    el('translationNote').textContent=imageMode?
      locked?'图片留在本机。更换图片后可重新选择翻译服务和语言。':
        shared?'图片在本机识别。点击翻译后发送待译文字，使用与客户端共享的额度。':
        '图片在本机识别。点击翻译后，仅发送待译文字给所选服务。':
      locked?'文件留在本机。翻页不会自动送译，更换文件后可重新选择服务和语言。':
        selected&&ocr?(shared?'仅发送选区内的待译文字，使用与客户端共享的额度。':'仅将选区内的待译文字发送给所选服务。'):
        shared?'文件留在本机。点击翻译仅发送本页待译文字，使用与客户端共享的额度。':
        '文件留在本机。点击翻译后，仅发送本页待译文字给所选服务。';
    controls.querySelector('.image-progress').classList.toggle('complete',received&&!working&&!waiting);
    el('resultHeading').textContent=received?'翻译结果':imageMode||ocr?'识别结果':'阅读文本';
    el('resultCount').textContent=available?count+(scanLines?' 行':' 段'):'';
    modes.hidden=!received;
    toggle.hidden=imageMode||!available||!original||!!selected&&!ocr;
    if(toggle.hidden&&!imageMode&&(!previewPending||!available))focusReading(false);
    for(const button of modes.children)button.setAttribute('aria-pressed',String(button.dataset.mode===mode));
    copyText.hidden=!available||working||!count;
    copyText.classList.toggle('commit',received&&!waiting);
    copyText.querySelector('span').textContent=copyTarget?'复制译文':'复制原文';
    copyText.title=copyTarget?'复制译文':'复制原文';
    copyText.onclick=()=>{
      const parts=copyTarget?translations:items.filter(line=>!low(line)).map(line=>line.text);
      return copy(parts.filter(Boolean).join('\n\n'),copyTarget?'译文':'原文');
    };
    empty.hidden=available;
    empty.classList.toggle('recognizing',recognizing);
    let title='识别图片中的文字',hint=selected?'点击「识别选区」读取所选区域。':'支持英语印刷体，可识别整张图片或框选区域。';
    if(!imageMode){
      title=error?'本页文字暂时无法读取':'本页没有文字层';
      hint=original?'支持在本机识别英语印刷体。可以识别整页，也可以在原版上框选。':
        previewPending?'原版载入后可以在本机识别文字。':'请尝试其他页面，或重新打开文件。';
      // 无文字层时让主操作与说明相邻。已提取到文字时把识别工具放回原版下方。
      const place=available?controls.querySelector('.image-hint'):empty;
      if(scanTools.parentElement!==place)place.append(scanTools);
    }
    if(ocr&&!available){title='没有识别到文字';hint='请尝试框选文字区域，或换一张更清晰的图片。';}
    if(recognizing){title='正在本机识别…';hint='识别完成后可核对原文，再选择翻译。';}
    empty.querySelector('h3').textContent=title;
    empty.querySelector('p').textContent=hint;
    if(fresh){
      lines=items;
      active=imageMode?lines?.findIndex(line=>!low(line))??-1:-1;
      results.scrollTop=0;
    }
    // 多批翻译只更新新到达的段落，避免长页每一批都重建、打断选择与滚动。
    if(!fresh&&mode===lastMode&&sourceLang===lastSource){
      for(const [i,line] of (items||[]).entries()){
        if(original&&line.width&&blocks[i].firstElementChild.disabled){
          const location=blocks[i].firstElementChild;
          location.disabled=false;
          location.title='在原版中'+location.getAttribute('aria-label');
        }
        if(translations[i]===lastTranslations[i])continue;
        const next=entry(line,i,translations[i],mode,lang);
        blocks[i].replaceWith(next);
        blocks[i]=next;
      }
    }else{
      const expanded=paper.querySelector('details')?.open;
      blocks=[];
      const content=document.createDocumentFragment(),uncertain=document.createElement('details');
      const summary=document.createElement('summary');
      summary.textContent='待核对 · '+((items?.length||0)-count)+(scanLines?' 行':' 段')+'未送译';
      uncertain.open=!count||(!fresh&&!!expanded);
      uncertain.append(summary);
      for(const [i,line] of (items||[]).entries()){
        const row=entry(line,i,translations[i],mode,lang);
        blocks.push(row);
        (low(line)?uncertain:content).append(row);
      }
      if(available&&count<items.length)content.append(uncertain);
      paper.replaceChildren(content);
    }
    lastMode=mode;
    lastSource=sourceLang;
    lastTranslations=translations;
    paper.hidden=!available;
    if(!available)results.scrollTop=0;
    if(!recognizing)show(active);
  }
  function reset(turning){
    if(turning&&narrow.matches)window.scrollTo(0,0);
    if(!turning){
      zoomMode=imageMode?'page':'width';
      focusReading(false);
    }
    active=-1;lines=null;blocks=[];lastTranslations=[];lastMode='';
    setTouchSelect(false);
    paper.replaceChildren();
    paper.hidden=true;
    notice.hidden=true;
    copyText.onclick=null;
    for(const id of ['translate','copyText','recognize','nativeText','whole','regionNote','touchSelect','toggleOriginal'])
      el(id).hidden=true;
    modes.hidden=true;
    empty.hidden=!turning;
    if(turning){
      empty.classList.remove('recognizing');
      empty.querySelector('h3').textContent='正在读取文字…';
      empty.querySelector('p').textContent='';
    }
    el('resultCount').textContent='';
    el('resultHeading').textContent='阅读文本';
    el('previewState').hidden=imageMode;
    el('previewState').textContent='正在载入原版…';
    zoomLabel.textContent='—';
    for(const button of controls.querySelectorAll('.image-zoom button'))button.disabled=true;
    controls.querySelector('.image-progress').classList.remove('complete');
    clearTimeout(noticeTimer);
    preview.style.removeProperty('width');
    stage.scrollTo(0,0);
  }
  return {ready,render,locate,reset,canCrop};
}
