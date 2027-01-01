/* 账号页和选项页共用目录。地址只携带栏目，搜索也只在静态目录中进行。 */
const FTSettingsNav = (() => {
  'use strict';
  const groups = [
    ['账号与会员',[
      ['usage','我的账号','person','套餐 权益 会员 用量 余额 额度 升级 退出 昵称 邮箱 资料 续费 账号中心'],
      ['devices','登录设备','system','管理 移除 安全 当前设备 下线'],
      ['privacy','数据与隐私','lock','功能 统计 使用 分享 数据 导入 旧收藏']
    ]],
    ['翻译设置',[
      ['general','通用设置','tune','基本设置 通用偏好 默认翻译范围 网页翻译语言 默认目标语言 原文语言 译文语言 语向 阅读方式 双语对照 仅译文 翻译样式 网页默认显示方式 正文优先 整页翻译 界面外观 主题 跟随系统 深色 浅色'],
      ['services','翻译服务','connector','网页与划词 输入框翻译 视频字幕 微软翻译 谷歌翻译 Google Microsoft FT 官方翻译 服务与额度 共享额度'],
      ['video','视频字幕','captions','YouTube 哔哩哔哩 B站 bilibili TikTok 字幕翻译语言 双轨 自动开启 字幕显示 双语 仅译文 仅原文 自动翻译字幕 取消授权'],
      ['pageFloat','网页浮标','float','悬浮球 位置 站点权限']
    ]],
    ['阅读与工具',[
      ['sites','站点规则','rules','网站 域名 正文 路径 输入框 预览 替换 禁用'],
      ['glossary','固定译法','terms','术语 词典 自定义词汇'],
      ['saved','我的收藏','bookmark','本机收藏 划词 输入框 收藏夹'],
      ['shortcuts','快捷键','keyboard','键盘 热键 打开快捷栏 操作 预览选中文字的译文 确认替换 取消预览 搜索设置 指向段落翻译']
    ]]
  ];
  const icon = name => '<svg class="ticon" aria-hidden="true"><use href="tool-icons.svg#'+name+'"/></svg>';
  function search(rail, items) {
    const field=rail.querySelector('input'), live=rail.querySelector('[role=status]');
    const sections=rail.querySelectorAll('.nav-group');
    const clean=s=>s.toLowerCase().replace(/\s+/g,'');
    function filter() {
      const words=field.value.trim().toLowerCase().split(/\s+/);
      let count=0;
      for (const {link,terms} of items) {
        link.hidden=!words.every(w=>clean(terms).includes(w));
        if (!link.hidden) count++;
      }
      for (const section of sections) section.hidden=!section.querySelector('a:not([hidden])');
      live.textContent=count?'':'没有匹配的设置';
      rail.classList.toggle('filtering',!!field.value);
      rail.querySelector('nav').scrollTo(0,0);
    }
    const reset=()=>{field.value='';filter();};
    field.oninput=filter;
    const inUse=()=>!rail.closest('[hidden], [inert]')&&!document.querySelector('dialog[open]');
    document.addEventListener('keydown',e=>{
      if (e.isComposing||!inUse())return;
      if ((e.ctrlKey||e.metaKey)&&!e.altKey&&e.code==='KeyK') {
        e.preventDefault();
        if(rail.classList.contains('slim'))rail.querySelector('#railToggle').click();
        field.focus();field.select();return;
      }
      if (!rail.contains(e.target))return;
      if (e.key==='Escape') {
        if(field.value){e.preventDefault();reset();field.focus();}
        else field.blur();
      } else if(e.key==='Enter'&&e.target===field) {
        e.preventDefault();items.find(x=>!x.link.hidden)?.link.click();
      } else if(e.key==='ArrowDown'||e.key==='ArrowUp') {
        const list=items.filter(x=>!x.link.hidden).map(x=>x.link);
        const index=list.indexOf(e.target);
        if (index<0&&e.target!==field)return;
        e.preventDefault();
        const next=index<0&&e.key==='ArrowUp'?list.length-1:index+(e.key==='ArrowDown'?1:-1);
        (list[next]||field).focus();
      }
    });
    return reset;
  }
  function mount(root) {
    const rail=root.querySelector('.settings-rail');
    const brand=document.querySelector('.app-bar .ft-wordmark');
    const back=document.getElementById('returnTab');
    rail.innerHTML='<div class="nav-brand"></div>'+
      '<label class="nav-search">'+icon('search')+'<input type="search" placeholder="搜索设置" aria-label="搜索设置" '+
      'autocomplete="off" spellcheck="false" aria-keyshortcuts="Control+K Meta+K"><kbd>Ctrl K</kbd></label>'+
      '<nav aria-label="扩展设置" id="settingsMenu"><p role="status"></p></nav>'+
      '<div class="nav-bottom"><button type="button" id="railToggle" aria-controls="settingsMenu">'+
      icon('collapse')+'<span></span></button></div>';
    const version=document.createElement('small');
    version.textContent='v'+chrome.runtime.getManifest().version;
    rail.querySelector('.nav-brand').append(brand,version);
    rail.querySelector('.nav-bottom').prepend(back);
    const nav=rail.querySelector('nav'),items=[];
    for (const [index,[title,rows]] of groups.entries()) {
      const part=document.createElement('div');
      part.className='nav-group';
      const heading=document.createElement('h2');
      heading.textContent=title;part.append(heading);
      for (const [id,label,symbol,keywords] of rows) {
        const account=index===0;
        const link=document.createElement('a');
        link.setAttribute('aria-label',label);
        link.title=label;
        link.innerHTML=icon(symbol)+'<span>'+label+'</span>';
        part.append(link);
        items.push({link,id,label,account,terms:label+' '+keywords+' '+id});
      }
      nav.append(part);
    }
    const toggle=rail.querySelector('#railToggle');
    const setSlim=value=>{
      rail.classList.toggle('slim',value);
      root.classList.toggle('rail-slim',value);
      const label=value?'展开侧栏':'收起侧栏';
      toggle.title=toggle.querySelector('span').textContent=label;
      toggle.setAttribute('aria-label',label);
      toggle.setAttribute('aria-expanded',String(!value));
      back.title='返回原网页';
      back.setAttribute('aria-label',back.title);
    };
    const key='ftSettingsRailSlim';
    setSlim(sessionStorage.getItem(key)==='true');
    toggle.onclick=()=>{
      const slim=!rail.classList.contains('slim');
      setSlim(slim);sessionStorage.setItem(key,String(slim));
    };
    const reset=search(rail,items);
    let selected;
    const byId=new Map(items.map(x=>[x.id,x]));
    // 首次解锁和改变窗口宽度时，把选中项留在侧栏或横向目录内，只滚动目录本身。
    function reveal(){
      const active=nav.querySelector('a[aria-current=page]');
      if(!active||active.hidden)return;
      const box=active.getBoundingClientRect(),parent=nav.getBoundingClientRect();
      if(!box.width)return;
      if(box.right>parent.right||box.left<parent.left)nav.scrollLeft+=box.left-parent.left-(parent.width-box.width)/2;
      if(box.top<parent.top||box.bottom>parent.bottom)nav.scrollTop+=box.top-parent.top-8;
    }
    new ResizeObserver(reveal).observe(nav);
    let frame;
    function select(id) {
      if(rail.classList.contains('filtering'))reset();
      const current=byId.get(id);
      if(current!==selected){
        selected?.link.removeAttribute('aria-current');
        current.link.setAttribute('aria-current','page');
        // 原生链接保留复制、新标签打开及旧地址直达的行为。普通点击由设置中心接管。
        if(selected?.account!==current.account){
          for(const item of items){
            const path=item.account===current.account?'':item.account?'account.html':'options.html';
            item.link.href=path+'#'+item.id;
          }
        }
        selected=current;
      }
      cancelAnimationFrame(frame);
      frame=requestAnimationFrame(reveal);
    }
    root.classList.add('settings-layout');
    return {select,find:id=>byId.get(id)};
  }
  return Object.freeze({mount,icon});
})();
