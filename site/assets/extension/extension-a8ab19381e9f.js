(() => {
  'use strict';
  const $ = selector => document.querySelector(selector);
  const all = selector => [...document.querySelectorAll(selector)];
  const pressed = (el, on) => el.setAttribute('aria-pressed',String(on));
  const label = (el, text) => {el.setAttribute('aria-label',text);el.title=text};
  const exp = (el, on) => el.setAttribute('aria-expanded',String(on));
  const palette=$('#palette'), burger=$('#menu'), nav=$('#nav');
  const tones=all('[data-tone]');
  function tone(value, persist=false) {
    if(!tones.some(b=>b.dataset.tone===value))return;
    document.documentElement.dataset.siteTone=value;
    tones.forEach(b=>pressed(b,b.dataset.tone===value));
    if(persist)try{localStorage.setItem('ft-site-palette',value)}catch{}
  }
  try{tone(localStorage.getItem('ft-site-palette'))}catch{}
  tones.forEach(b=>b.addEventListener('click',()=>{tone(b.dataset.tone,true);palette.open=false;palette.querySelector('summary').focus()}));
  function menu(open) {
    nav.classList.toggle('open',open); exp(burger,open);
    label(burger,open?'收起导航':'展开导航');
    if(open){palette.open=false;if(burger.matches(':focus-visible'))nav.querySelector('a').focus({preventScroll:true})}
  }
  burger.addEventListener('click',()=>menu(!nav.classList.contains('open')));
  nav.addEventListener('click',e=>{if(e.target.closest('a'))menu(false)});
  document.addEventListener('focusin',e=>{
    if(!palette.contains(e.target))palette.open=false;
    if(!nav.contains(e.target)&&!burger.contains(e.target))menu(false);
  });
  matchMedia('(max-width:900px)').addEventListener('change',()=>menu(false));
  function group(attr,choose) {
    const buttons=all('[data-'+attr+']');
    function select(button) {
      const id=button.getAttribute('aria-controls');
      buttons.forEach(b=>{pressed(b,b===button);document.getElementById(b.getAttribute('aria-controls')).hidden=b!==button});
      choose?.(id);
    }
    buttons.forEach((button,i)=>{
      button.addEventListener('click',()=>select(button));
      button.addEventListener('keydown',e=>{
        const n=buttons.length,j=({ArrowRight:(i+1)%n,ArrowLeft:(i+n-1)%n,Home:0,End:n-1})[e.key];
        if(Number.isInteger(j)){e.preventDefault();buttons[j].focus({preventScroll:true});select(buttons[j])}
      });
    });
    return select;
  }
  const guides=group('guide');
  $('#after-install').addEventListener('click',()=>{const b=$('[data-guide=start]');guides(b);b.focus()});
  const photos = {
  "bilibili-captions": [
    "/assets/extension/screens/bilibili-captions.webp?v=d0b385812adc",
    713,
    462
  ],
  "bilibili-dual": [
    "/assets/extension/screens/bilibili-dual.webp?v=fb8f09cfe1bf",
    821,
    462
  ],
  "center-general": [
    "/assets/extension/screens/center-general.webp?v=a6831aac721b",
    1100,
    820
  ],
  "center-pageFloat": [
    "/assets/extension/screens/center-pageFloat.webp?v=1e68aac95b0b",
    1100,
    820
  ],
  "center-services": [
    "/assets/extension/screens/center-services.webp?v=cde943dbf534",
    1100,
    820
  ],
  "center-shortcuts": [
    "/assets/extension/screens/center-shortcuts.webp?v=a5aa719a8857",
    1100,
    820
  ],
  "center-video": [
    "/assets/extension/screens/center-video.webp?v=68a486c6681a",
    1100,
    820
  ],
  "guide-pick": [
    "/assets/extension/screens/guide-pick.webp?v=806c8c4327bd",
    940,
    591
  ],
  "guide-step1": [
    "/assets/extension/screens/guide-step1.webp?v=22f4519db198",
    940,
    591
  ],
  "guide-step2": [
    "/assets/extension/screens/guide-step2.webp?v=9b61295e0c90",
    940,
    591
  ],
  "guide-step3": [
    "/assets/extension/screens/guide-step3.webp?v=0b9307378be4",
    940,
    591
  ],
  "image-open": [
    "/assets/extension/screens/image-open.webp?v=7bdb5d358ad1",
    1440,
    930
  ],
  "image-original": [
    "/assets/extension/screens/image-original.webp?v=30f38f9a04af",
    1440,
    930
  ],
  "image-target": [
    "/assets/extension/screens/image-target.webp?v=ea3e200e3c7d",
    1440,
    930
  ],
  "image-translated": [
    "/assets/extension/screens/image-translated.webp?v=1f465ae052be",
    1440,
    930
  ],
  "input-preview": [
    "/assets/extension/screens/input-preview.webp?v=9bf78f45d0b4",
    880,
    548
  ],
  "input-replaced": [
    "/assets/extension/screens/input-replaced.webp?v=a9775a811558",
    880,
    548
  ],
  "panel": [
    "/assets/extension/screens/panel.webp?v=13d8f1bca92e",
    360,
    443
  ],
  "panel-settings": [
    "/assets/extension/screens/panel-settings.webp?v=be9d81e97cef",
    360,
    443
  ],
  "panel-signedout": [
    "/assets/extension/screens/panel-signedout.webp?v=845ae66cc70c",
    360,
    422
  ],
  "pdf-locate": [
    "/assets/extension/screens/pdf-locate.webp?v=c2599eb8eda2",
    1440,
    930
  ],
  "pdf-original": [
    "/assets/extension/screens/pdf-original.webp?v=6ead4f2ce0d0",
    1440,
    930
  ],
  "pdf-target": [
    "/assets/extension/screens/pdf-target.webp?v=37c3e9921d64",
    1440,
    930
  ],
  "pdf-translated": [
    "/assets/extension/screens/pdf-translated.webp?v=28595e757a6b",
    1440,
    930
  ],
  "tiktok-captions": [
    "/assets/extension/screens/tiktok-captions.webp?v=8e11341e14f5",
    415,
    606
  ],
  "tiktok-dual": [
    "/assets/extension/screens/tiktok-dual.webp?v=cf23fc733657",
    447,
    794
  ],
  "tiktok-web-popup": [
    "/assets/extension/screens/tiktok-web-popup.webp?v=acac048a5457",
    360,
    467
  ],
  "tt-style": [
    "/assets/extension/screens/tt-style.webp?v=38ce0303c7a0",
    415,
    606
  ],
  "web-earth-before": [
    "/assets/extension/screens/web-earth-before.webp?v=7b263997908a",
    1160,
    800
  ],
  "web-earth-dual": [
    "/assets/extension/screens/web-earth-dual.webp?v=72dff0154a90",
    1160,
    800
  ],
  "web-earth-target": [
    "/assets/extension/screens/web-earth-target.webp?v=26b3d4364c00",
    1160,
    800
  ],
  "web-reader-active": [
    "/assets/extension/screens/web-reader-active.webp?v=3768d8141b55",
    360,
    443
  ],
  "web-reader-before": [
    "/assets/extension/screens/web-reader-before.webp?v=f4c12f82e57d",
    928,
    589
  ],
  "web-reader-dual": [
    "/assets/extension/screens/web-reader-dual.webp?v=0f67e5d2581a",
    928,
    589
  ],
  "web-reader-target": [
    "/assets/extension/screens/web-reader-target.webp?v=1fc5e34cb827",
    928,
    589
  ],
  "word-result": [
    "/assets/extension/screens/word-result.webp?v=38de7706d465",
    1040,
    650
  ],
  "word-selection": [
    "/assets/extension/screens/word-selection.webp?v=b3f5b6d21e35",
    1040,
    650
  ],
  "youtube-captions": [
    "/assets/extension/screens/youtube-captions.webp?v=e68a58370efa",
    872,
    654
  ],
  "youtube-frame": [
    "/assets/extension/screens/youtube-frame.webp?v=00d72ec2b8d9",
    872,
    654
  ],
  "youtube-life": [
    "/assets/extension/screens/youtube-life.webp?v=e66c34bf0ce7",
    872,
    654
  ],
  "yt-stanford": [
    "/assets/extension/screens/yt-stanford.webp?v=5459faf57f8d",
    947,
    710
  ]
};
  const sets = {
  "youtube": {
    "title": "YouTube",
    "active": 0,
    "items": [
      [
        "youtube-life",
        "翻译面板",
        "底栏的蓝绿色图标是 FT。点它旁边的小箭头，打开字幕翻译面板。"
      ],
      [
        "yt-stanford",
        "字幕样式",
        "点「字幕样式」分别调整中英文字号、颜色和位置。面板里是样式例句，底栏上方是 YouTube 原字幕。"
      ],
      [
        "youtube-captions",
        "收起面板后",
        "收起面板，鼠标移开后底栏会隐藏。视频上方仍然显示英文原句和浅绿色的中文译文。"
      ],
      [
        "youtube-frame",
        "播放下一段",
        "播放同一场演讲的下一段，FT 会跟着视频更新原文和译文。"
      ]
    ]
  },
  "walk": {
    "title": "哔哩哔哩",
    "active": 0,
    "items": [
      [
        "bilibili-dual",
        "翻译面板",
        "在底栏「自动」左侧找到 FT，点图标旁的小箭头打开面板。"
      ],
      [
        "guide-step1",
        "找到 FT",
        "把鼠标移到播放器上，底部「自动」左边的蓝绿色图标就是 FT。"
      ],
      [
        "guide-pick",
        "选语言",
        "点 FT 右边的小箭头，在「译文语言」搜索并选择简体中文。"
      ],
      [
        "guide-step2",
        "开启前",
        "选好服务和「双语」模式，再点「开启字幕翻译」。这张图显示的是点击前的状态。"
      ],
      [
        "guide-step3",
        "调样式",
        "点「字幕样式」分别调整原文和译文。上方小窗用于预览样式。"
      ],
      [
        "bilibili-captions",
        "收起面板后",
        "收起 FT 面板，在画面上方对照英文和中文。底栏中 FT 图标下方的蓝色短线仍然亮着。"
      ]
    ]
  },
  "tiktok": {
    "title": "TikTok",
    "active": 0,
    "items": [
      [
        "tiktok-dual",
        "翻译面板",
        "点右上角 FT 旁的小箭头展开面板。FT 双语字幕在面板下方，底部单行英文由 TikTok 提供。"
      ],
      [
        "tiktok-web-popup",
        "视频开关",
        "在浏览器工具栏打开 FT，开启「视频字幕」。下方另有「画面字幕」入口。本例使用平台提供的原字幕。"
      ],
      [
        "tt-style",
        "字幕样式",
        "另一条 TED 短片。点视频右上角 FT 旁的小箭头可调字幕高度与背景。样式框里是内置例句。"
      ],
      [
        "tiktok-captions",
        "收起面板后",
        "收起翻译面板，FT 双语字幕回到画面上方，下方仍保留 TikTok 的原字幕。"
      ]
    ]
  },
  "pages": {
    "title": "网页翻译",
    "active": 1,
    "items": [
      [
        "web-earth-before",
        "图文原页",
        "NASA 地球专题的原始英文首页"
      ],
      [
        "web-earth-dual",
        "图文双语",
        "FT 在 NASA 的英文标题和短句下方显示中文"
      ],
      [
        "web-earth-target",
        "图文译文",
        "仅译文模式保留原站图片和导航"
      ],
      [
        "web-reader-before",
        "长文原页",
        "IANA 文档原页，正文和相关链接都是英文。"
      ],
      [
        "web-reader-dual",
        "长文双语",
        "绿色竖线标出译文，每段英文下方都有相应的中文。"
      ],
      [
        "web-reader-target",
        "长文译文",
        "正文只显示中文，页面顶部的导航仍是英文。"
      ],
      [
        "web-reader-active",
        "还原网页",
        "翻译生效后，主按钮变为「还原网页」"
      ]
    ]
  },
  "pick": {
    "title": "划词翻译",
    "active": 1,
    "items": [
      [
        "word-selection",
        "选中短语",
        "选中正文里的英文短语后，旁边会出现翻译按钮。"
      ],
      [
        "word-result",
        "查看译文",
        "FT 在原网页上弹出翻译卡片，所选短语用黄色标出。"
      ]
    ]
  },
  "input": {
    "title": "输入框翻译",
    "active": 0,
    "items": [
      [
        "input-preview",
        "预览译文",
        "英文仍在输入框，卡片里可以复制译文或确认替换。"
      ],
      [
        "input-replaced",
        "确认替换后",
        "确认替换后，输入框变为中文。这个本地练习页没有发送按钮。"
      ]
    ]
  },
  "image": {
    "title": "图片翻译",
    "active": 2,
    "items": [
      [
        "image-open",
        "打开图片",
        "本地打开一张三栏英文图片，尚未识别文字。"
      ],
      [
        "image-original",
        "识别结果",
        "本机识别出 13 行英文，整理成 7 段。核对后再点「翻译文字」。"
      ],
      [
        "image-translated",
        "双语",
        "选中第一段后，左侧原图框出标题，右侧按顺序显示 7 段双语。"
      ],
      [
        "image-target",
        "译文",
        "右侧切成中文，左侧保留未改动的原图。"
      ]
    ]
  },
  "pdf": {
    "title": "PDF 翻译",
    "active": 2,
    "items": [
      [
        "pdf-original",
        "翻译前",
        "打开五页的 PDF，当前第 1 页有 7 段可读取的英文。"
      ],
      [
        "pdf-locate",
        "定位段落",
        "点右侧段落，在左侧原版中找到它对应的位置。"
      ],
      [
        "pdf-translated",
        "双语",
        "点「翻译本页」后，左边保留图文版式，右边按段对照。"
      ],
      [
        "pdf-target",
        "译文",
        "右侧只看中文时，仍可对照左侧的原版 PDF。"
      ]
    ]
  },
  "panel": {
    "title": "扩展面板",
    "active": 0,
    "items": [
      [
        "panel",
        "主面板",
        "工具栏面板里可以选语言、翻译此页、开启字幕和打开文件"
      ],
      [
        "panel-settings",
        "快捷设置",
        "点齿轮后，可分别选择翻译服务并进入全部设置"
      ],
      [
        "web-reader-active",
        "还原网页",
        "翻译生效后，主按钮变为「还原网页」"
      ],
      [
        "tiktok-web-popup",
        "视频已开",
        "在 TikTok 视频页开启快捷栏的「视频字幕」开关后，可看到画面字幕入口"
      ],
      [
        "panel-signedout",
        "登录入口",
        "第一次打开 FT 面板可以登录已有账号，右上角也能注册新账号。"
      ]
    ]
  },
  "settings": {
    "title": "设置中心",
    "active": 0,
    "items": [
      [
        "center-general",
        "通用设置",
        "调整网页语言、界面外观、阅读方式和默认翻译范围。"
      ],
      [
        "center-video",
        "视频字幕",
        "单独设置字幕语言和显示方式，查看哪些网站已获自动翻译授权。"
      ],
      [
        "center-services",
        "翻译服务",
        "分别为网页、视频字幕和输入框选择翻译服务。"
      ],
      [
        "center-pageFloat",
        "网页浮标",
        "设置网页浮标的翻译语言。开启时 Chrome 会请求相应的网站访问权限。"
      ],
      [
        "center-shortcuts",
        "快捷键",
        "查看打开扩展、悬停翻译和预览输入框译文的快捷键。"
      ]
    ]
  }
};
  function usePhoto(el,key){
    const file=photos[key];
    if(!file)throw new Error('没有找到实拍图 '+key);
    el.src=file[0];el.width=file[1];el.height=file[2];
    el.dataset.still=key;
  }
  all('img[data-still]').forEach(el=>usePhoto(el,el.dataset.still));
  const view=$('#lightbox'),pan=$('#pan'),large=$('#big'),scale=$('#scale');
  let collection,which,returnTo;
  function zoom(on,initial=false){
    const ft=['youtube-life','bilibili-dual','tiktok-dual'].includes(large.dataset.still);
    pressed(scale,on);scale.querySelector('span').textContent=on?'适应窗口':ft?'放大 FT':'放大查看';
    label(scale,on?'适应窗口':ft?'放大 FT 图标和翻译面板':'放大查看');
    pan.classList.toggle('zoomed',on);
    const w=photos[large.dataset.still][1];
    if(!on){pan.scrollLeft=0;pan.scrollTop=0;return}
    const key=large.dataset.still;
    const focusArea={
      'guide-step1':[.584,.915], 'guide-pick':[.818,.52], 'guide-step2':[.818,.57], 'guide-step3':[.818,.57],
      'yt-stanford':[.821,.635], 'youtube-life':[.803,.778], 'youtube-captions':[.5,.095,.594], 'youtube-frame':[.5,.095,.7],
      'bilibili-dual':[.748,.675], 'tiktok-dual':[.535,.236], 'bilibili-captions':[.425,.087,.652], 'tiktok-captions':[.5,.13,.85], 'tt-style':[.59,.404]
    }[key];
    large.style.setProperty('--big',Math.round(innerWidth<=650?Math.max(w,pan.clientWidth*1.35):Math.max(w*1.1,large.classList.contains('narrow')?680:Math.min(2200,pan.clientWidth*1.55)))+'px');
    pan.scrollLeft=0;pan.scrollTop=0;
    if(focusArea){
      const [x,y,span]=focusArea;
      if(key==='youtube-life'){
        large.style.setProperty('--big',Math.round(Math.min(w*2.45,(pan.clientWidth-14)/.386,(pan.clientHeight-16)/.462))+'px');
      }
      if(key==='bilibili-dual'){
        large.style.setProperty('--big',Math.round(Math.min(w*1.9,(pan.clientWidth-14)/.50,(pan.clientHeight-12)/.365))+'px');
      }
      if(key==='tiktok-dual'){
        large.style.setProperty('--big',Math.round(Math.min(w*1.75,(pan.clientWidth-14)/.918,(pan.clientHeight-8)/.85))+'px');
      }
      if(initial && span){
        large.style.setProperty('--big',Math.round(Math.min(w*1.08,(pan.clientWidth-18)/span))+'px');
      }
      pan.scrollLeft=large.offsetWidth*x-pan.clientWidth/2;
      pan.scrollTop=large.offsetHeight*y-pan.clientHeight/2;
      return;
    }
    if(innerWidth<=650){
      const px=({walk:.64,youtube:.65,image:.55,pdf:.55,settings:.27,input:.06,pick:.56,pages:0,cover:0})[collection]??0;
      pan.scrollLeft=large.offsetWidth*px;
      pan.scrollTop=large.offsetHeight*({walk:.12,youtube:.18,image:.134,pdf:.134,settings:.04,input:.13,pick:.41})[collection]||0;
    }
  }
  function showFrame(index){
    const set=sets[collection],n=set.items.length;
    which=(index+n)%n;
    const [key,name,desc]=set.items[which];
    usePhoto(large,key);large.alt=desc;
    large.classList.toggle('narrow',photos[key][1]<450&&collection==='panel');
    $('#light-title').textContent=set.title+' · '+name;
    $('#light-count').textContent=(which+1)+' / '+n;
    $('#light-description').textContent=desc;
    $('#prev').hidden=$('#next').hidden=n===1;
    zoom(false);
    updateJumpRow();
    if(innerWidth<=555 && !stepsToggle.matches('[aria-expanded=true]')){
      if(['youtube-captions','youtube-frame','bilibili-captions'].includes(key))zoom(true,true);
      else if(key.startsWith('guide-')||key==='yt-stanford')zoom(true);
    }
  }

  const stepsToggle=$('#steps-toggle'),stepsPane=$('#steps-panel'),row=$('#jump-row');
  const tips={"youtube":["打开一条有字幕的视频，把鼠标移到播放器上。","在底栏找到蓝绿色 FT 图标，点右边的小箭头。","选择目标语言和「双语」，保持在当前标签页，点「开启字幕翻译」。"],"walk":["在播放器底栏点「字幕」，先确认能看到原文。有些视频需要登录 B 站。","在清晰度选项左边找到 FT，点小箭头，选好译文语言和服务。","选择「双语」，保持在当前标签页，点「开启字幕翻译」。"],"tiktok":["在 TikTok「更多」里打开「字幕」。这条短片开启自动字幕，并关闭了「始终翻译作品」。","在视频右上角点 FT 旁的小箭头，选好语言和「双语」。","点「开启字幕翻译」，停留在页面等原字幕出现。可以在「字幕样式」里调整位置。"],"pages":["在外文网页上打开 FT 面板，选择翻译语言。","在「翻译此页」右边选择「双语」，再点「翻译此页」。","切到「仅译文」可单独看中文。读完点「还原网页」。"],"pick":["在 FT 主面板打开「划词翻译」。","在网页上选中一个词或一句话，点旁边的「翻译」。","在原处查看、复制译文。"],"input":["打开面板中的「输入框翻译」。","选中输入框的文字，按 Alt + Shift + I 预览。","核对后再点「替换」，发送仍由你决定。"],"image":["点 FT 面板底部的「图片识别」，打开本机图片。","点「识别整张图像」或框选范围，核对识别出的英文。","点「翻译文字」，可以对照双语，也可以单独看中文。"],"pdf":["点面板底部的「PDF 翻译」，选择本地文件。","翻到目标页，点「翻译本页」。","点右侧任一段落，在左侧定位原文。下一页按需翻译。"],"panel":["在浏览器工具栏点 FT 图标，或按 Alt + Shift + F。","用已有账号登录，选择语言和翻译服务。","翻译网页、开启视频字幕，或从下方打开本机图片和 PDF。"],"settings":["打开 FT 面板，点右上角的齿轮。","点「全部设置」，用左侧菜单切换页面。","选择网页阅读方式、字幕语言和相应的翻译服务。"]};
  function steps(open){
    exp(stepsToggle,open);stepsPane.hidden=!open;
    stepsToggle.textContent=open?'收起':'步骤';
    stepsToggle.setAttribute('aria-label',open?'收起操作步骤':'展开操作步骤');
    if(open)stepsPane.scrollTop=0;
  }
  function updateJumpRow(){
    [...row.children].forEach((el,i)=>pressed(el,i===which));
    const current=row.children[which];
    if(current){row.scrollLeft=current.offsetLeft-row.offsetLeft-(row.clientWidth-current.offsetWidth)/2}
  }
  function openPicture(el){
    returnTo=el;collection=el.dataset.photo;
    stepsPane.querySelector('ol').replaceChildren(...tips[collection].map(line=>{
      const li=document.createElement('li');li.textContent=line;return li;
    }));
    row.replaceChildren(...sets[collection].items.map((item,i)=>{
      const btn=document.createElement('button');btn.type='button';btn.textContent=item[1];
      btn.addEventListener('click',()=>showFrame(i));
      btn.addEventListener('keydown',e=>{
        if(!['ArrowLeft','ArrowRight'].includes(e.key))return;
        e.preventDefault();e.stopPropagation();
        showFrame(i+(e.key==='ArrowRight'?1:-1));row.children[which].focus({preventScroll:true})
      });
      return btn;
    }));
    steps(!!el.dataset.guideOpen);view.showModal();
    showFrame(Number(el.dataset.index||0));refresh(true);
  }
  stepsToggle.addEventListener('click',()=>{steps(stepsPane.hidden);zoom(false)});
  all('[data-photo]').forEach(b=>b.addEventListener('click',()=>openPicture(b)));
  view.addEventListener('close',()=>refresh(true));
  $('#close').addEventListener('click',()=>view.close());
  view.addEventListener('close',()=>{if(returnTo?.isConnected)returnTo.focus({preventScroll:true})});
  view.addEventListener('click',e=>{
    if(e.target!==view)return;
    const r=view.getBoundingClientRect();
    if(e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom)view.close();
  });
  $('#prev').addEventListener('click',()=>showFrame(which-1));
  $('#next').addEventListener('click',()=>showFrame(which+1));
  scale.addEventListener('click',()=>zoom(!pan.classList.contains('zoomed')));
  let drag=null,wasDragged=false;
  large.draggable=false;
  large.addEventListener('pointerdown',e=>{
    wasDragged=false;
    if(e.pointerType!=='mouse'||e.button!==0||!pan.classList.contains('zoomed'))return;
    drag={x:e.clientX,y:e.clientY,l:pan.scrollLeft,t:pan.scrollTop};
    large.setPointerCapture(e.pointerId);
  });
  large.addEventListener('pointermove',e=>{
    if(!drag)return;
    const x=e.clientX-drag.x,y=e.clientY-drag.y;
    if(Math.abs(x)+Math.abs(y)<5&&!wasDragged)return;
    wasDragged=true;pan.classList.add('drag');
    pan.scrollLeft=drag.l-x;pan.scrollTop=drag.t-y;
  });
  function finish(){drag=null;pan.classList.remove('drag')}
  large.addEventListener('lostpointercapture',finish);
  large.addEventListener('pointercancel',finish);
  large.addEventListener('click',e=>{
    if(wasDragged){wasDragged=false;return}
    const box=large.getBoundingClientRect(),rx=(e.clientX-box.left)/box.width,ry=(e.clientY-box.top)/box.height;
    const enlarge=!pan.classList.contains('zoomed');zoom(enlarge);
    if(enlarge){pan.scrollLeft=rx*large.offsetWidth-pan.clientWidth/2;pan.scrollTop=ry*large.offsetHeight-pan.clientHeight/2}
  });
  view.addEventListener('keydown',e=>{
    if(e.altKey||e.ctrlKey||e.metaKey)return;
    if(pan.classList.contains('zoomed')&&e.target===pan)return;
    if(e.key==='ArrowLeft'||e.key==='ArrowRight'){
      e.preventDefault();showFrame(which+(e.key==='ArrowLeft'?-1:1));
    }
  });
  document.addEventListener('keydown',e=>{
    if(e.key!=='Escape'||view.open)return;
    if(palette.open){palette.open=false;palette.querySelector('summary').focus()}
    if(nav.classList.contains('open')){menu(false);burger.focus()}
  });
  document.addEventListener('pointerdown',e=>{
    if(!palette.contains(e.target))palette.open=false;
    if(!nav.contains(e.target)&&!burger.contains(e.target))menu(false);
  });

  // 两个展示区共享一次计时。用户的选择保留在各自区域，切换浏览器标签不会丢失。
  const reduced=matchMedia('(prefers-reduced-motion: reduce)');
  let staticMode=reduced.matches;
  const delay=3000;
  let running=null,activeDeck=null,timer=0,circle=null,tick=0;
  const decks=all('[data-deck]').map(el=>({
    el,id:el.dataset.deck,stage:el.querySelector('.frames'),dial:el.querySelector('.dial'),
    tabs:[...el.querySelectorAll('[data-choice]')],frames:[...el.querySelectorAll('.frame')],
    index:0,enabled:!staticMode && !el.hasAttribute('data-manual'),hover:false,manualChoice:false
  }));
  function pick(d,i,manual=false){
    i=(i+d.frames.length)%d.frames.length;
    if(manual){d.enabled=false;d.manualChoice=true}
    const before=d.index;d.index=i;
    d.el.dataset.active=i;
    d.tabs.forEach((t,n)=>{
      const active=i===n, panel=d.frames[n];
      t.tabIndex=active?0:-1;t.setAttribute('aria-selected',String(active));
      panel.inert=!active;panel.setAttribute('aria-hidden',String(!active));
      panel.classList.toggle('retired',!active&&n===before);
      panel.classList.toggle('chosen',active);
    });
    if(d.id==='video'){
      const how=$('#video-help'),active=d.frames[i].querySelector('.photo');
      how.dataset.photo=active.dataset.photo;how.dataset.index=active.dataset.index;
      how.setAttribute('aria-label','字幕怎么开，查看'+d.tabs[i].getAttribute('aria-label')+'操作步骤');
    }
    if(manual)refresh(true);
  }
  function showDial(d){
    const moving=d===running,button=d.dial;
    if(!button)return;
    const what=d.el.getAttribute('aria-label')+'轮播';
    button.classList.toggle('playing',d.enabled);
    d.el.dataset.rotating=String(moving);
    label(button,(d.enabled?'暂停':'播放')+what);
  }
  function clearCycle(){
    clearTimeout(timer);timer=0;circle?.cancel();circle=null;running=null;
  }
  function focusDeck(){
    let top=null,best=0;
    for(const d of decks){
      if(!d.dial)continue;
      const s=d.stage.getBoundingClientRect(),seen=Math.max(0,Math.min(s.bottom,innerHeight)-Math.max(s.top,0));
      const frac=seen/Math.max(1,Math.min(s.height,innerHeight));
      if(frac<.4)continue;
      const rating=frac-.27*Math.abs((s.top+s.bottom)*.5-innerHeight*.5)/innerHeight;
      if(rating>best){best=rating;top=d}
    }
    return top;
  }
  function refresh(force=false){
    const d=focusDeck();
    activeDeck=d;
    const next=!document.hidden&&!view.open&&d?.enabled&&!d.hover?d:null;
    if(!force&&running===next)return;
    clearCycle();running=next;
    decks.forEach(showDial);
    if(!next)return;
    const progress=next.dial.querySelector('.progress');
    if(!staticMode&&progress.animate)circle=progress.animate([{strokeDashoffset:1},{strokeDashoffset:0}],{duration:delay,easing:'linear',fill:'forwards'});
    timer=setTimeout(()=>{
      if(next===running&&next.enabled&&!document.hidden&&!view.open&&focusDeck()===next&&!next.hover)pick(next,next.index+1);
      refresh(true);
    },delay);
  }
  for(const d of decks){
    d.tabs.forEach((b,i)=>{
      b.addEventListener('click',()=>pick(d,i,true));
      b.addEventListener('keydown',e=>{
        let ix=({Home:0,End:d.tabs.length-1,ArrowLeft:i-1,ArrowRight:i+1})[e.key];
        if(ix===undefined)return;
        e.preventDefault();pick(d,ix,true);d.tabs[d.index].focus({preventScroll:true});
      });
    });
    d.dial?.addEventListener('click',()=>{
      d.enabled=!d.enabled;d.manualChoice=true;d.hover=false;
      if(d.enabled&&focusDeck()!==d)d.el.scrollIntoView({block:'center',behavior:'instant'});
      refresh(true);
    });
    d.el.addEventListener('focusin',event=>{
      if(event.target.closest('.dial')||!event.target.matches(':focus-visible'))return;
      d.enabled=false;d.manualChoice=true;refresh(true);
    });
    d.stage.addEventListener('pointermove',e=>{
      if(!d.dial||e.pointerType!=='mouse'||d.hover||(!e.movementX&&!e.movementY))return;
      if(e.target.closest('button')){d.hover=true;refresh()}
    },{passive:true});
    d.stage.addEventListener('pointerout',e=>{
      if(e.pointerType==='mouse'&&!e.relatedTarget?.closest?.('.photo,.see-guide')){
        d.hover=false;refresh()
      }
    },{passive:true});
    d.el.addEventListener('pointerleave',()=>{d.hover=false;refresh()});
    let touch=null,skipClick=false,swipedAt=-Infinity,stillTarget=null,startedAt=0,retryTap=0;
    // 快速横滑后，部分触屏浏览器会吞掉紧接着的一次点击。
    // 只对本组中同一按钮上的单指轻触做处理，滚动、长按和双指手势都交给浏览器。
    function dropPendingTap(){clearTimeout(retryTap);retryTap=0;stillTarget=null}
    d.stage.addEventListener('touchstart',e=>{
      dropPendingTap();
      startedAt=performance.now();
      skipClick=false;touch=e.touches.length===1?[e.touches[0].clientX,e.touches[0].clientY]:null;
      if(touch&&startedAt-swipedAt<1350)stillTarget=e.target.closest('.frame.chosen button[data-photo]');
      d.hover=true;refresh();
    },{passive:true});
    d.stage.addEventListener('touchmove',e=>{
      if(stillTarget&&(!touch||e.touches.length!==1||Math.hypot(e.touches[0].clientX-touch[0],e.touches[0].clientY-touch[1])>9))stillTarget=null;
    },{passive:true});
    d.stage.addEventListener('touchend',e=>{
      d.hover=false;
      if(touch&&e.changedTouches.length){
        const x=e.changedTouches[0].clientX-touch[0],y=e.changedTouches[0].clientY-touch[1];
        if(Math.abs(x)>42&&Math.abs(x)>1.5*Math.abs(y)){
          swipedAt=performance.now();stillTarget=null;
          skipClick=true;pick(d,d.index+(x<0?1:-1),true);
          setTimeout(()=>{skipClick=false},450);
        }else if(stillTarget&&e.touches.length===0&&Math.hypot(x,y)<=9&&performance.now()-startedAt<410){
          const button=stillTarget,point=e.changedTouches[0];
          const hits=()=>button.contains(document.elementFromPoint(point.clientX,point.clientY));
          const activate=()=>{
            if(!view.open&&!document.hidden&&button.closest('.frame.chosen')&&hits())button.click();
          };
          if(e.cancelable&&hits()){e.preventDefault();activate()}
          else retryTap=setTimeout(activate,110);
        }
      }
      touch=null;stillTarget=null;refresh()
    },{passive:false});
    d.stage.addEventListener('touchcancel',()=>{dropPendingTap();touch=null;d.hover=false;refresh()},{passive:true});
    d.stage.addEventListener('click',e=>{
      dropPendingTap();
      if(skipClick){skipClick=false;e.preventDefault();e.stopImmediatePropagation();return}
      if(e.target.closest('[data-photo]')){d.enabled=false;d.manualChoice=true;refresh(true)}
    },true);
    pick(d,0);
  }
  const videoHelp=$('#video-help');
  function holdDemo(){decks[0].enabled=false;decks[0].manualChoice=true;refresh(true)}
  videoHelp.addEventListener('click',holdDemo,true);
  videoHelp.addEventListener('focus',()=>{if(videoHelp.matches(':focus-visible'))holdDemo()});
  const aliases={reading:['read',0],tools:['read',1],input:['read',2],more:['read',3],pdf:['read',4],settings:['guide',2]};
  function follow(hash=location.hash){
    const name=hash.slice(1);
    if(aliases[name]){
      const [id,i]=aliases[name],d=decks.find(t=>t.id===id);
      pick(d,i,name!=='reading');d.el.scrollIntoView({behavior:'instant',block:'center'});
    }else if(name==='voice'){$('#voice').open=true;$('#voice').scrollIntoView({block:'center',behavior:'instant'})}
    else if(name==='demo'){$('#demo').scrollIntoView({block:'center',behavior:'instant'})}
    refresh(true);
  }
  window.addEventListener('hashchange',()=>follow());
  for(const a of all('a[href^="#"]'))a.addEventListener('click',e=>{
    if(e.ctrlKey||e.metaKey||e.altKey||e.shiftKey)return;
    if(a.hash===location.hash&&aliases[a.hash.slice(1)]){e.preventDefault();follow()}
  });
  const side=all('.rail a'),areas=side.map(b=>$(b.hash));
  function updatePosition(){
    tick=0;let here=areas.findLastIndex(s=>s.getBoundingClientRect().top<innerHeight*.47);
    if(scrollY+innerHeight>=document.documentElement.scrollHeight-10)here=areas.length-1;
    side.forEach((link,i)=>{if(i===Math.max(here,0))link.setAttribute('aria-current','location');else link.removeAttribute('aria-current')});
    refresh();
  }
  function redraw(){if(!tick)tick=requestAnimationFrame(updatePosition)}
  addEventListener('scroll',redraw,{passive:true});
  addEventListener('resize',redraw);
  document.addEventListener('visibilitychange',()=>refresh(true));
  window.addEventListener('pagehide',clearCycle);
  window.addEventListener('pageshow',()=>refresh(true));
  reduced.addEventListener?.('change',event=>{
    staticMode=event.matches;
    for(const d of decks){
      if(staticMode)d.enabled=false;
      else if(d.dial&&!d.manualChoice)d.enabled=true;
    }
    refresh(true);
  });
  document.addEventListener('keydown',event=>{
    if(event.code!=='Space'||event.defaultPrevented||!activeDeck||view.open||event.target.closest('button,a,input,summary,select,textarea,[contenteditable]'))return;
    if(event.target!==document.body||event.altKey||event.ctrlKey||event.metaKey||event.shiftKey)return;
    event.preventDefault();activeDeck.dial.click();
  });
  addEventListener('load',()=>{follow();redraw()});
  updatePosition();refresh(true);

  // 复用官网 WebGL 波纹。低功耗设备和不支持 WebGL 的浏览器使用同配色静帧。
  const hero=$('.hero'),paper=$('.print'),canvas=$('#signal'),root=document.documentElement;
  let field,checked=false,onscreen=true,stamp=0,waveT=0,frameId=0,idle=null;
  const compact=matchMedia('(max-width:820px),(max-aspect-ratio:1/1)');
  function fallback(){
    field=null;root.classList.remove('field-on');
  }
  function drawWave(now){
    frameId=0;
    if(!onscreen||document.hidden||staticMode||view.open)return;
    if(!checked){
      checked=true;
      try{
        if(window.FTSignalThread&&canvas.transferControlToOffscreen)field=window.FTSignalThread(canvas,fallback);
        else if(window.FTSignal){const possible=window.FTSignal(canvas);if(possible&&!possible.software)field=possible}
      }catch{fallback()}
    }
    if(!field){
      if(!idle&&paper.animate)idle=paper.animate([{transform:'scale(1.003)'},{transform:'scale(1.024) translate(.43%,.35%)'},{transform:'scale(1.003)'}],{duration:9150,iterations:Infinity,easing:'ease-in-out'});
      idle?.play();return;
    }
    const tick=stamp?Math.min(34,now-stamp):0;stamp=now;waveT+=tick*.00081;
    const w=hero.clientWidth,h=hero.clientHeight,scale=Math.min(1.5,devicePixelRatio||1,Math.sqrt(1440000/(w*h)));
    try{
      const painted=field.draw({w:Math.round(w*scale),h:Math.round(h*scale),portrait:compact.matches?1:0,open:1,time:waveT,power:.23,tone:root.dataset.siteTone,dx:0,dy:0});
      if(painted)root.classList.add('field-on');
    }catch{fallback()}
    frameId=requestAnimationFrame(drawWave);
  }
  function resume(){
    cancelAnimationFrame(frameId);stamp=0;idle?.pause();
    if(staticMode||navigator.connection?.saveData||matchMedia('(forced-colors: active)').matches){
      root.classList.remove('field-on');idle?.cancel();idle=null;return
    }
    frameId=requestAnimationFrame(drawWave)
  }
  if('IntersectionObserver' in window)new IntersectionObserver(entries=>{onscreen=entries[entries.length-1].isIntersecting;resume()}).observe(hero);
  new MutationObserver(resume).observe(view,{attributeFilter:['open']});
  document.addEventListener('visibilitychange',resume);
  reduced.addEventListener?.('change',resume);
  canvas.addEventListener('webglcontextlost',fallback);
  resume();
})();
