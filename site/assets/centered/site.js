(() => {
  'use strict';

  // 首屏已经恢复了配色，只在访客主动切换时写入偏好。
  const palette = document.querySelector('.site-palette');
  if (palette) {
    const root = document.documentElement;
    const storageKey = 'ft-site-palette';
    const paletteSummary = palette.querySelector('summary');
    const options = [...palette.querySelectorAll('[data-palette-option]')];
    const setPalette = (tone) => {
      root.dataset.siteTone = tone;
      options.forEach((option) => {
        option.setAttribute('aria-pressed', String(option.dataset.paletteOption === tone));
      });
    };
    setPalette(root.dataset.siteTone);
    options.forEach((option) => {
      option.addEventListener('click', () => {
        const tone = option.dataset.paletteOption;
        setPalette(tone);
        try { localStorage.setItem(storageKey, tone); } catch (error) { /* 存储不可用时仅当前页生效 */ }
        palette.open = false;
        paletteSummary.focus();
      });
    });
    document.addEventListener('click', (event) => {
      if (palette.open && !palette.contains(event.target)) palette.open = false;
    });
    palette.addEventListener('keydown', (event) => {
      if (event.key === 'Escape' && palette.open) {
        event.preventDefault();
        palette.open = false;
        paletteSummary.focus();
      }
    });
  }

  // 两个示例只展开各自的前文，不请求麦克风或在线同传。
  document.querySelectorAll('.history-toggle').forEach((button) => {
    const earlier = document.getElementById(button.getAttribute('aria-controls'));
    // 网课示例在无脚本时直接展示全文，能交互时才从当前句开始。
    earlier.hidden = button.getAttribute('aria-expanded') === 'false';
    button.addEventListener('click', () => {
      earlier.hidden = !earlier.hidden;
      button.setAttribute('aria-expanded', String(!earlier.hidden));
      button.textContent = earlier.hidden ? '全文' : '字幕';
    });
  });

  // 一条音轨对应三句字幕。定位、暂停和续播共享音频的实际播放位置。
  const player = document.getElementById('lake-audio');
  const playback = document.getElementById('play-captions');
  const activeCue = document.getElementById('lake-current');
  const cues = [...document.querySelectorAll('#lake-history .cue'), activeCue.cloneNode(true)];
  const lakeToggle = document.querySelector('[aria-controls="lake-history"]');
  const instruction = document.getElementById('demo-instruction');
  const bar = playback.closest('.playbar');
  const panel = playback.closest('.caption-window');
  const label = panel.querySelector('.demo-muted');
  const timeline = Array.from(bar.querySelectorAll('[data-cue]'));
  const starts = timeline.map(item => Number(item.dataset.start));
  let current = cues.length - 1;
  let idle = true;
  let failed = false;
  let frame;
  let lastStep = -1;

  const show = index => {
    if (current === index) return;
    current = index;
    activeCue.replaceChildren(...cues[index].cloneNode(true).childNodes);
    instruction.textContent = String(index + 1).padStart(2, '0') + ' / ' + String(cues.length).padStart(2, '0');
    timeline.forEach((item, i) => {
      if (i === index) item.setAttribute('aria-current', 'true');
      else item.removeAttribute('aria-current');
    });
  };

  // 复用原来的三段波形按钮，每段 24 个采样取自网页实际播放的音频。
  document.addEventListener('DOMContentLoaded', () => {
    timeline.forEach((item, index) => {
      const levels = item.dataset.peaks.split(',');
      item.style.flexGrow = (starts[index+1] ?? 8) - starts[index];
      item.querySelectorAll('i').forEach((line, k) => {
        line.style.setProperty('--peak', levels[k] + 'px');
        line.style.removeProperty('--delay');
      });
    });
  });

  function syncAudio() {
    if (idle || bar.hidden) return;
    const t = player.currentTime;
    let index = starts.length - 1;
    while (index > 0 && t < starts[index]) index--;
    show(index);
    const end = starts[index + 1] ?? (player.duration || 8);
    const step = Math.min(23, Math.floor((t - starts[index]) * 24 / (end - starts[index])));
    const cursor = index * 24 + step;
    if (cursor === lastStep) return;
    lastStep = cursor;
    timeline.forEach((item, i) => {
      item.querySelectorAll('i').forEach((line, k) => {
        line.classList.toggle('heard', i * 24 + k <= cursor);
        line.classList.toggle('reading-now', i * 24 + k === cursor);
      });
    });
  }
  const tick = () => {
    syncAudio();
    if (!player.paused && !player.ended && !document.hidden) frame = requestAnimationFrame(tick);
  };
  function controls() {
    const playing = !player.paused && !player.ended && !failed;
    playback.querySelector('path').setAttribute('d', playing ? 'M6 4h4v16H6zM14 4h4v16h-4z' : 'M7 4v16l13-8Z');
    const text = failed ? '重试播放' : playing ? '暂停朗读' : player.ended ? '重新播放' : idle ? '播放英文旁白' : '继续朗读';
    playback.querySelector('span').textContent = text;
    playback.title = text;
    bar.classList.toggle('playing', playing);
    bar.classList.toggle('in-track', !idle);
    cancelAnimationFrame(frame);
    if (playing) tick();
  }
  function problem() {
    failed = true;
    player.pause();
    label.textContent = '点击重试';
    controls();
  }
  function listen(index) {
    if (failed || player.error) player.load();
    failed = false;
    label.textContent = '有声示例';
    idle = false;
    if (typeof index === 'number') {
      player.currentTime = starts[index];
      show(index);
    }
    const ready = player.play();
    controls();
    ready?.catch(error => {
      if (error.name !== 'AbortError') problem();
    });
  }
  player.addEventListener('play', controls);
  player.addEventListener('playing', controls);
  player.addEventListener('pause', controls);
  player.addEventListener('timeupdate', syncAudio);
  player.addEventListener('seeked', syncAudio);
  player.addEventListener('ended', () => {
    idle = true;
    lastStep = -1;
    show(cues.length - 1);
    controls();
  });
  player.addEventListener('error', problem);
  // 所有有声播放均由用户按键触发，切后台或离开演示不自动续播。
  playback.addEventListener('click', () => {
    if (!player.paused) player.pause();
    else listen(idle || player.ended ? 0 : failed ? current : undefined);
  });
  timeline.forEach((item, i) => item.addEventListener('click', () => listen(i)));
  lakeToggle.addEventListener('click', () => {
    player.pause();
    const full = lakeToggle.getAttribute('aria-expanded') === 'true';
    bar.hidden = full;
    panel.classList.toggle('full-text', full);
    if (full) show(cues.length - 1);
    else syncAudio();
  });
  document.addEventListener('visibilitychange', () => { if (document.hidden) player.pause(); });
  window.addEventListener('pagehide', () => player.pause());
  if ('IntersectionObserver' in window) {
    new IntersectionObserver(entries => {
      if (!entries[entries.length - 1].isIntersecting) player.pause();
    }, {root:document.querySelector('.page-scroll')}).observe(panel);
  }
  controls();


  // 部分浏览器刷新页面时会将内层滚动区归零。只恢复字幕与场景的直达链接。
  if (performance.getEntriesByType('navigation')[0]?.type === 'reload') {
    window.addEventListener('pageshow', () => requestAnimationFrame(() => {
      if (!['#how', '#features'].includes(location.hash)) return;
      if (document.querySelector('.page-scroll')?.scrollTop === 0) {
        document.getElementById(location.hash.slice(1))?.scrollIntoView({behavior: 'instant', block: 'start'});
      }
    }), {once: true});
  }

  // 转发规范地址，避免把预览域名、分享参数或当前锚点带到电脑上。
  const siteUrl = document.querySelector('link[rel="canonical"]').href;
  document.querySelectorAll('.copy-site').forEach((button) => {
    const status = button.closest('.hero, .mobile-transfer').querySelector('.handoff');
    button.addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(siteUrl);
        status.textContent = '已复制官网链接，请发到 Windows 电脑上打开。';
      } catch {
        // 内置浏览器可能禁用剪贴板，保留可长按选择的完整地址。
        const address = document.createElement('span');
        address.textContent = siteUrl;
        status.replaceChildren('请长按复制到 Windows 电脑：', address);
      }
    });
  });

  const scroller = document.querySelector('.page-scroll');
  // 仅套餐卡片在屏内时播放扫光和浮动，正文与图片不参与入场动画。
  if ('IntersectionObserver' in window) {
    const planMotion = new IntersectionObserver((entries) => {
      entries.forEach((entry) => entry.target.classList.toggle('is-visible', entry.isIntersecting));
    }, { root: scroller });
    document.querySelectorAll('#plan-cards .plan').forEach((card) => planMotion.observe(card));
  }

  const imageDialog = document.getElementById('preview-dialog');
  // 按客户端的侧栏顺序浏览，软件强调色与官网配色各自独立。
  const setupAppPreview = () => {
    const preview = document.getElementById('accent-preview');
    const link = preview.querySelector('a');
    const caption = document.getElementById('accent-caption');
    const picker = document.getElementById('app-page');
    const pages = [...picker.options];
    const accents = [...document.querySelectorAll('.accent-switch button')];
    const toggle = document.getElementById('app-playback');
    const progress = toggle.querySelector('.playback-progress');
    const motion = matchMedia('(prefers-reduced-motion: reduce)');
    const interval = Number(scroller.dataset.rotationMs) || 3000;
    let visible = !('IntersectionObserver' in window);
    let playing = false;
    let timer, prepareTimer, ring;
    let shown = { page: 0, tone: 0 };
    let target = shown;
    let failed = null;

    const schedule = () => {
      clearTimeout(timer);
      clearTimeout(prepareTimer);
      ring?.cancel();
      // 离屏、切后台或暂停时撤销尚未解码完成的自动切换，手动选择仍有效。
      if (target.automatic) {
        target = shown;
        preview.removeAttribute('aria-busy');
      }
      if (!playing || !visible || document.hidden || target !== shown) return;
      if (!motion.matches) {
        ring = progress.animate?.([{ strokeDashoffset: '1' }, { strokeDashoffset: '0' }], interval);
      }
      const page = (shown.page + 1) % pages.length;
      const tone = (shown.tone + 1) % accents.length;
      // 快到翻页时才取下一张，避免每轮额外等待网络。暂停、离屏和省流时不预取。
      let nextImage;
      if (!navigator.connection?.saveData) {
        prepareTimer = setTimeout(() => {
          nextImage = new Image(1750, 1140);
          nextImage.src = pages[page].dataset[accents[tone].dataset.accent];
        }, Math.max(0, interval - 1000));
      }
      timer = setTimeout(() => show(page, tone, true, false, nextImage), interval);
    };
    // 画廊、缩略图与灯箱共享原来的请求序列和暂停规则。
    const setPlaying = (enabled) => {
      playing = enabled;
      toggle.classList.toggle('playing', playing);
      toggle.title = playing ? '暂停轮播' : '播放轮播';
      toggle.setAttribute('aria-label', toggle.title);
      caption.setAttribute('aria-live', playing ? 'off' : 'polite');
      schedule();
    };
    const show = async (page, tone, automatic = false, fromPager = false, prepared) => {
      if (!automatic) setPlaying(false);
      const request = { page, tone, automatic, fromPager };
      target = request;
      preview.setAttribute('aria-busy', 'true');
      const accent = accents[tone].dataset.accent;
      const url = pages[page].dataset[accent];
      const label = pages[page].text + ' · ' + accents[tone].textContent.trim();
      const current = link.querySelector('img:not([inert])');
      if (current.getAttribute('src') !== url || !current.naturalWidth) {
        // 每次只取所需的一张。新图解码完再覆盖旧图，快速连选时只展示最后一次请求。
        const image = prepared || new Image(1750, 1140);
        image.alt = 'Fast Translation ' + label;
        image.dataset.tone = accent;
        if (!prepared) image.src = url;
        try {
          await image.decode();
        } catch {
          if (request !== target) return;
          target = shown;
          picker.selectedIndex = shown.page;
          setPlaying(false);
          failed = request;
          caption.textContent = '第 ' + (page + 1) + ' 页图片加载失败';
          preview.removeAttribute('aria-busy');
          preview.dispatchEvent(new CustomEvent('ft-preview-error', {detail: request}));
          return;
        }
        if (request !== target) return;
        if (automatic && !motion.matches && image.animate) {
          current.inert = true;
          link.append(image);
          const fade = image.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 220, easing: 'ease-out' });
          fade.onfinish = fade.oncancel = () => current.remove();
        } else {
          link.replaceChildren(image);
        }
        link.href = url;
      }
      failed = null;
      shown = target = { page, tone };
      picker.selectedIndex = page;
      preview.dataset.page = pages[page].value;
      preview.dataset.accent = toggle.parentElement.dataset.accent = accent;
      accents.forEach((button, i) => button.setAttribute('aria-pressed', String(i === tone)));
      caption.textContent = link.dataset.preview = label;
      preview.removeAttribute('aria-busy');
      preview.dispatchEvent(new CustomEvent('ft-preview-change', {detail: {page, tone, automatic}}));
      schedule();
    };

    const pause = () => setPlaying(false);
    const step = (by) => {
      const base = target.automatic ? shown : target;
      // 顺序翻页时允许跳过坏图，界面仍保留最后成功的一张。手动选择失败不会移动目录位置。
      const cursor = target === shown && failed?.fromPager ? failed.page : base.page;
      show((cursor + by + pages.length) % pages.length, base.tone, false, true);
    };
    document.getElementById('app-previous').addEventListener('click', () => step(-1));
    document.getElementById('app-next').addEventListener('click', () => step(1));
    picker.addEventListener('pointerdown', pause);
    picker.addEventListener('change', () => show(picker.selectedIndex, target.tone));
    accents.forEach((button, tone) => button.addEventListener('click', () => show(target.automatic ? shown.page : target.page, tone)));
    toggle.addEventListener('click', () => setPlaying(!playing));
    link.addEventListener('pointerdown', pause);
    link.addEventListener('click', pause);
    document.getElementById('look').addEventListener('focusin', (event) => {
      if (event.target !== toggle && event.target.matches(':focus-visible')) pause();
    });
    document.addEventListener('visibilitychange', schedule);
    motion.addEventListener?.('change', pause);
    if ('IntersectionObserver' in window) {
      const observer = new IntersectionObserver((entries) => {
        visible = entries[entries.length - 1].intersectionRatio >= 0.35;
        schedule();
      }, { root: scroller, threshold: 0.35 });
      observer.observe(link);
    }
    preview.addEventListener('ft-preview-step', (event) => step(event.detail));
    preview.addEventListener('ft-preview-pause', pause);
    preview.addEventListener('ft-preview-retry', () => {
      if (failed) show(failed.page, failed.tone, false, failed.fromPager);
    });
    preview.addEventListener('ft-preview-select', event => show(event.detail, target.automatic ? shown.tone : target.tone));
    toggle.parentElement.dataset.accent = preview.dataset.accent;
    setPlaying(!motion.matches && !navigator.connection?.saveData);
  };
  setupAppPreview();

  // 原图链接可在无脚本环境中使用，也保留浏览器的修饰键与新标签页操作。
  const bindDialog = (dialog, selector, prepare) => {
    if (typeof dialog.showModal !== 'function') return;
    document.querySelectorAll(selector).forEach((link) => {
      link.setAttribute('aria-haspopup', 'dialog');
      link.setAttribute('aria-controls', dialog.id);
      link.addEventListener('click', (event) => {
        if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        prepare?.(link);
        dialog.showModal();
        dialog.dispatchEvent(new CustomEvent('ft-dialog-open', {detail: link}));
      });
    });
    dialog.addEventListener('click', (event) => {
      if (event.target !== dialog) return;
      const bounds = dialog.getBoundingClientRect();
      if (event.clientX < bounds.left || event.clientX > bounds.right ||
          event.clientY < bounds.top || event.clientY > bounds.bottom) dialog.close();
    });
  };
  bindDialog(document.getElementById('contact-dialog'), '[data-contact]');
  bindDialog(imageDialog, '[data-preview]', (link) => {
    const title = link.dataset.preview;
    const image = imageDialog.querySelector('img');
    const source = link.querySelector('img:not([inert])');
    image.width = source?.naturalWidth || 735;
    image.height = source?.naturalHeight || 341;
    image.src = link.href;
    image.alt = source?.alt || '英文单词 charge 的音标、释义、词形和考试标签';
    imageDialog.querySelector('h2').textContent = title;
    imageDialog.querySelector('a').href = link.href;
  });

  // 最后再显示增强控件，脚本缺失或未执行时，静态示例与下载入口仍可完整阅读。
  document.documentElement.classList.add('js');

  const scrollKeys = ['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '];
  document.addEventListener('keydown', (event) => {
    // v196：未聚焦任何控件时，把浏览器的原生翻页交给正文；不接管按钮、链接或弹窗里的按键。
    if (event.target === document.body && scrollKeys.includes(event.key)) scroller.focus({ preventScroll: true });
  });
  const setupSectionNav = () => {
    const links = [...document.querySelectorAll('.section-nav a')];
    const sections = links.map((link) => document.getElementById(link.hash.slice(1)));
    const activationLine = 48;
    let current = -1;
    let frame = 0;
    const update = () => {
      frame = 0;
      // v190：以内容越过视口上缘为准，避免很高的分节因露出比例太小而一直无法点亮。
      const atEnd = Math.ceil(scroller.scrollTop + scroller.clientHeight) >= scroller.scrollHeight;
      const visibleTop = scroller.getBoundingClientRect().top;
      const next = atEnd ? links.length - 1 : Math.max(0, sections.findLastIndex(
        (section) => section.getBoundingClientRect().top <= visibleTop + activationLine
      ));
      if (current === next) return;
      links[current]?.removeAttribute('aria-current');
      links[next].setAttribute('aria-current', 'location');
      current = next;
    };
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(update);
    };
    scroller.addEventListener('scroll', schedule, { passive: true });
    window.addEventListener('resize', schedule);
    window.addEventListener('pageshow', schedule);
    update();
  };
  setupSectionNav();
})();
