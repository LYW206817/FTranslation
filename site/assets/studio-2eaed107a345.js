(() => {
  'use strict';
  const root = document.documentElement;
  const qs = s => document.querySelector(s);
  const menu = qs('#menu-toggle');
  const nav = qs('#primary-nav');
  const palette = qs('.site-palette');
  const compact = matchMedia('(max-width: 1000px)');

  let fromDrawer = false;
  const contact = qs('#contact-dialog');
  nav.querySelector('[data-contact]').addEventListener('click', () => {
    fromDrawer = nav.classList.contains('open');
  }, {capture:true});
  contact.addEventListener('close', () => {
    if (fromDrawer && compact.matches) menu.focus({preventScroll:true});
    fromDrawer=false;
  });
  const setMenu = open => {
    menu.setAttribute('aria-expanded', String(open));
    menu.setAttribute('aria-label', open ? '收起导航' : '展开导航');
    menu.querySelector('use').setAttribute('href', open ? '#i-close' : '#i-menu');
    nav.classList.toggle('open', open);
    if (open) palette.open = false;
  };
  menu.addEventListener('click', () => {
    const opening = !nav.classList.contains('open');
    setMenu(opening);
    if (opening && menu.matches(':focus-visible')) nav.querySelector('a').focus({preventScroll:true});
  });
  compact.addEventListener('change', () => setMenu(false));
  document.addEventListener('click', e => {
    if (menu.contains(e.target) || !nav.classList.contains('open')) return;
    if (!nav.contains(e.target) || e.target.closest('a')) setMenu(false);
  });
  document.addEventListener('focusin', e => {
    if (nav.classList.contains('open') && !menu.contains(e.target) && !nav.contains(e.target)) setMenu(false);
    if (palette.open && !palette.contains(e.target)) palette.open = false;
  });
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && nav.classList.contains('open')) {
      setMenu(false);
      menu.focus({preventScroll:true});
    }
  });

  // 波形只标示示例分句，三段各自是带名称的定位按钮，不采集或播放声音。
  const patterns = [[4,7,13,20,15,9,13,16,7,10,5,9,12,20,9,5,14,18,11,8,5,9,4,3],
                    [3,6,9,14,11,8,16,20,16,9,6,5,8,10,7,14,17,22,12,16,12,7,5,3],
                    [5,8,13,18,22,13,18,11,6,11,9,7,5,12,16,10,13,18,12,7,10,9,6,4]];
  document.querySelectorAll('.track button').forEach((button,i) => {
    patterns[i].forEach((v,j) => {
      const peak = document.createElement('i');
      peak.setAttribute('aria-hidden', 'true');
      peak.style.setProperty('--peak', v + 'px');
      peak.style.setProperty('--delay', (j*.128) + 's');
      button.append(peak);
    });
  });

  const preview = qs('#accent-preview');
  const imageLink = preview.querySelector('a');
  const strip = qs('#strip');
  const contactSheet = strip.closest('details');
  const options = Array.from(qs('#app-page').options);
  const dialog = qs('#preview-dialog');
  const zoom = dialog.querySelector('.preview-zoom');
  const pane = dialog.querySelector('.preview-image');
  const img = pane.querySelector('img');
  const pager = dialog.querySelector('.preview-pager');
  const paging = (by) => preview.dispatchEvent(new CustomEvent('ft-preview-step', {detail:by}));
  const pause = () => preview.dispatchEvent(new CustomEvent('ft-preview-pause'));
  const select = (page) => preview.dispatchEvent(new CustomEvent('ft-preview-select', {detail:page}));
  const two = n => String(n).padStart(2,'0');
  let selected = 0;
  let isGallery = false;

  // 缩略图只索引已有文件。主图仍通过原有的解码、状态竞争处理和自动播放机制加载。
  const thumbnails = options.map((option, i) => {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'thumb';
    btn.setAttribute('aria-controls', 'accent-preview');
    const thumbnail = new Image(1750,1140);
    thumbnail.alt = '';
    thumbnail.loading = 'lazy';
    thumbnail.decoding = 'async';
    const status = document.createElement('span');
    status.className = 'thumb-status';
    status.textContent = '图片未加载，点击重试';
    status.setAttribute('aria-hidden', 'true');
    const label = '第 ' + (i+1) + ' 页，' + option.text;
    const setFailed = failed => {
      thumbnail.classList.toggle('failed', failed);
      status.hidden = !failed;
      btn.setAttribute('aria-label', failed ? label + '，图片未加载，点击重试' : label);
    };
    let source;
    const load = (retry = false) => {
      const next = option.dataset[preview.dataset.accent];
      if (!next || (!retry && next === source)) return;
      source = next;
      const request = new URL(source, document.baseURI);
      if (retry) request.searchParams.set('retry', Date.now());
      setFailed(false);
      thumbnail.src = request.href;
    };
    setFailed(false);
    thumbnail.addEventListener('error', () => setFailed(true));
    thumbnail.addEventListener('load', () => setFailed(false));
    const desc = document.createElement('span');
    const pageNum = document.createElement('small');
    pageNum.textContent = two(i+1);
    desc.append(pageNum,option.text);
    btn.append(thumbnail,status,desc);
    btn.addEventListener('click', () => {
      if (thumbnail.classList.contains('failed')) load(true);
      else select(i);
    });
    strip.append(btn);
    return {btn,load};
  });
  const thumbs = thumbnails.map(({btn}) => btn);
  const loadThumbnails = () => {
    if (contactSheet.open) thumbnails.forEach(({load}) => load());
  };
  contactSheet.addEventListener('toggle', loadThumbnails);
  const horizontal = matchMedia('(max-width: 820px)');
  // 只改变缩略条内部的滚动位置，不把正在阅读的页面带回画廊。
  function alignThumb(i) {
    const count = horizontal.matches && innerWidth > 600 ? 4 : 3;
    const start = Math.min(thumbs.length - count, Math.max(0,i - 1));
    const target = thumbs[start].getBoundingClientRect();
    const first = thumbs[0].getBoundingClientRect();
    if (horizontal.matches) strip.scrollLeft = target.left-first.left;
    else strip.scrollTop = target.top-first.top;
  }
  const previous = qs('.strip-previous');
  const next = qs('.strip-next');
  const updateEdges = () => {
    const pos = horizontal.matches ? strip.scrollLeft : strip.scrollTop;
    const end = horizontal.matches ? strip.scrollWidth-strip.clientWidth : strip.scrollHeight-strip.clientHeight;
    previous.disabled = pos < 1;
    next.disabled = pos >= end-1;
  };
  function scrollThumbs(by) {
    pause();
    if (horizontal.matches) strip.scrollBy({left:by*strip.clientWidth});
    else strip.scrollBy({top:by*strip.clientHeight});
  }
  previous.addEventListener('click', () => scrollThumbs(-1));
  next.addEventListener('click', () => scrollThumbs(1));
  strip.addEventListener('pointerdown',pause);
  strip.addEventListener('wheel',pause,{passive:true});
  strip.addEventListener('scroll',updateEdges,{passive:true});
  strip.addEventListener('keydown',e => {
    if (e.ctrlKey || e.altKey || e.metaKey) return;
    const i = thumbs.indexOf(e.target);
    const to = {ArrowLeft:i-1,ArrowUp:i-1,ArrowRight:i+1,ArrowDown:i+1,Home:0,End:thumbs.length-1}[e.key];
    if (!Number.isInteger(to) || i === -1) return;
    e.preventDefault();
    const page = (to + thumbs.length) % thumbs.length;
    thumbs[page].focus({preventScroll:true});
    select(page);
  });
  const summaries = {
    home: '原文和译文左右对照', speech: '预览双语字幕，选择同传模式',
    speechhistory: '按时间回看原文和译文', document: '拖入文档，另存译文',
    word: '查看音标与释义', phrase: '给短语添加例句和备注', sentence: '收藏读过的句子',
    review: '翻开答案，给记忆打分', plan: '查看套餐与本月用量',
    account: '管理账号和登录设备', settings: '设置快捷键和强调色'
  };
  const retries = [...document.querySelectorAll('.preview-retry')];
  retries.forEach(button => button.addEventListener('click', () => preview.dispatchEvent(new Event('ft-preview-retry'))));
  const refreshStrip = () => {
    if (retries.includes(document.activeElement)) {
      (dialog.open ? pager.lastElementChild : imageLink).focus({preventScroll:true});
    }
    retries.forEach(button => button.hidden = true);
    preview.classList.remove('failed');
    qs('.shot-summary').textContent = summaries[preview.dataset.page];
    const idx = options.findIndex(o => o.value===preview.dataset.page);
    selected = Math.max(0,idx);
    qs('.view-index').textContent = two(selected+1) + ' / ' + two(options.length);
    thumbs.forEach((btn,i) => {
      btn.tabIndex = i === selected ? 0 : -1;
      btn.setAttribute('aria-pressed',String(i===selected));
    });
    loadThumbnails();
    alignThumb(selected);
    updateEdges();
  };
  if ('ResizeObserver' in window) {
    new ResizeObserver(() => {alignThumb(selected);updateEdges()}).observe(strip);
  } else window.addEventListener('resize',refreshStrip);
  refreshStrip();

  const setZoom = active => {
    pane.classList.toggle('magnified',active);
    qs('#preview-guide').hidden = !active;
    zoom.setAttribute('aria-pressed',String(active));
    zoom.title = active ? '适合窗口' : '放大细节';
    zoom.setAttribute('aria-label',zoom.title);
    zoom.querySelector('use').setAttribute('href',active ? '#i-fit' : '#i-zoom');
    img.style.removeProperty('width');
    if (active) {
      pane.scrollTop = 0;
      // 以 1750px 原始截图坐标框出正文，避免初次放大后只看到半句原文。
      const shot = isGallery ? preview.dataset.page : img.src.includes('word-card') ? 'wordcard' : 'speech';
      const region = { home:[344,700], speech:[337,852], speechhistory:[875,840],
        word:[872,852], phrase:[872,852], sentence:[872,852], review:[600,870],
        document:[545,990], plan:[340,940], account:[344,940], settings:[345,900] }[shot];
      if (region) {
        const [left,width] = region;
        const scale = Math.min(1, (pane.clientWidth - 1)/width);
        img.style.width = Math.round(1750*scale)+'px';
        pane.scrollLeft = Math.max(0, left*scale - Math.max(0, (pane.clientWidth-width*scale)/2));
      } else pane.scrollLeft = 0;
    } else pane.scrollTo(0,0);
  };
  const syncDialog = () => {
    const visible = imageLink.querySelector('img:not([inert])');
    img.src = imageLink.href;
    img.alt = visible.alt;
    dialog.querySelector('h2').textContent = imageLink.dataset.preview;
    dialog.querySelector('a').href = imageLink.href;
    pager.querySelector('span').textContent = two(selected+1) + ' / ' + two(options.length);
  };
  preview.addEventListener('ft-preview-change', () => {
    refreshStrip();
    if (isGallery && dialog.open) {
      syncDialog();
      if (pane.classList.contains('magnified')) setZoom(true);
    }
  });
  preview.addEventListener('ft-preview-error', e => {
    preview.classList.add('failed');
    retries[0].hidden = false;
    if (isGallery && dialog.open) {
      retries[1].hidden = false;
      pager.querySelector('span').textContent = '第 ' + (e.detail.page + 1) + ' 页加载失败';
    }
  });
  dialog.addEventListener('ft-dialog-open', e => {
    isGallery = e.detail === imageLink;
    retries[1].hidden = true;
    pager.hidden = !isGallery;
    if (isGallery) syncDialog();
    setZoom(matchMedia('(max-width: 820px)').matches);
  });
  dialog.addEventListener('close', () => { isGallery=false; setZoom(false); });
  qs('.gallery-expand').addEventListener('click', () => imageLink.click());
  zoom.addEventListener('click', () => setZoom(!pane.classList.contains('magnified')));
  pager.firstElementChild.addEventListener('click', () => paging(-1));
  pager.lastElementChild.addEventListener('click', () => paging(1));
  const arrows = e => {
    if (e.ctrlKey || e.metaKey || e.altKey || e.shiftKey) return;
    if (e.key==='ArrowLeft' || e.key==='ArrowRight') {
      e.preventDefault();
      paging(e.key==='ArrowLeft' ? -1 : 1);
    }
  };
  dialog.addEventListener('keydown',e => {
    if (isGallery && !pane.classList.contains('magnified')) arrows(e);
  });
  imageLink.addEventListener('keydown',arrows);

  // 原图不拦截纵向滚动及双指缩放。查看细节时，横向拖动用于平移。
  function swipe(el, enabled) {
    let start;
    el.addEventListener('touchstart',e => {
      start = enabled() && e.touches.length === 1 ? e.touches[0] : null;
    },{passive:true});
    // 只接管明确的单指横滑，避免快速翻页后浏览器惯性手势吞掉下一次轻触。
    el.addEventListener('touchmove', e => {
      if (!start || !enabled() || e.touches.length !== 1) return;
      const dx = e.touches[0].clientX - start.clientX;
      const dy = e.touches[0].clientY - start.clientY;
      if (e.cancelable && Math.abs(dx)>10 && Math.abs(dx)>Math.abs(dy)*1.45) e.preventDefault();
    }, {passive:false});
    el.addEventListener('touchcancel',()=> {start=null;});
    el.addEventListener('touchend',e => {
      if (!start || !enabled()) return;
      const dx = e.changedTouches[0].clientX-start.clientX;
      const dy = e.changedTouches[0].clientY-start.clientY;
      start = null;
      if (Math.abs(dx)>40 && Math.abs(dx)>Math.abs(dy)*1.45) paging(dx<0?1:-1);
    }, {passive:true});
  }
  swipe(imageLink,()=>true);
  swipe(pane,()=>isGallery && !pane.classList.contains('magnified'));
  root.classList.add('studio-ready');
})();
