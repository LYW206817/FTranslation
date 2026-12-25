(() => {
  'use strict';

  // 默认闪电蓝 → 湖青并记住手动选择；左侧保持纯白，右侧与点缀色随双彩主题切换。
  const palette = document.querySelector('.site-palette');
  if (palette) {
    const root = document.documentElement;
    const storageKey = 'ft-site-palette';
    const validTones = ['bolt-lake', 'blue', 'lake', 'violet'];
    const paletteSummary = palette.querySelector('summary');
    const options = [...palette.querySelectorAll('[data-palette-option]')];
    const setPalette = (tone) => {
      const next = validTones.includes(tone) ? tone : 'bolt-lake';
      root.dataset.siteTone = next;
      options.forEach((option) => {
        option.setAttribute('aria-pressed', String(option.dataset.paletteOption === next));
      });
      return next;
    };
    setPalette(root.dataset.siteTone || 'bolt-lake');
    options.forEach((option) => {
      option.addEventListener('click', () => {
        const tone = setPalette(option.dataset.paletteOption);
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

  // 演示只切换本地示意，不请求翻译接口，避免访客把营销演示当成真实翻译结果。
  const tabs = [...document.querySelectorAll('[data-demo]')];
  const instructions = {
    live: '「字幕」看当前句 · 「全文」回看本轮译文',
    sentence: '选中文字 → 点「翻译」→ 查看译文',
    word: '单个英文单词 → 本地词典 → 保存与复习',
    image: '框选屏幕 → 识别文字 → 对照译图'
  };
  const selectDemo = (selected) => {
    tabs.forEach((tab) => {
      const active = tab === selected;
      tab.setAttribute('aria-selected', String(active));
      tab.tabIndex = active ? 0 : -1;
      document.getElementById(tab.getAttribute('aria-controls')).hidden = !active;
    });
    document.getElementById('demo-instruction').textContent = instructions[selected.dataset.demo];
    document.querySelector('.demo-reset').hidden = selected.dataset.demo !== 'sentence';
  };
  tabs.forEach((tab, index) => {
    tab.addEventListener('click', () => selectDemo(tab));
    tab.addEventListener('keydown', (event) => {
      let next;
      if (event.key === 'ArrowRight') next = (index + 1) % tabs.length;
      if (event.key === 'ArrowLeft') next = (index + tabs.length - 1) % tabs.length;
      if (event.key === 'Home') next = 0;
      if (event.key === 'End') next = tabs.length - 1;
      if (next === undefined) return;
      event.preventDefault();
      selectDemo(tabs[next]);
      tabs[next].focus();
    });
  });

  document.querySelectorAll('.contexts a[href="#how"], .reading-example a').forEach((link) => {
    link.addEventListener('click', () => selectDemo(document.getElementById('tab-sentence')));
  });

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

  const result = document.getElementById('sentence-result');
  let resultAnimation;
  document.querySelector('.demo-reset').addEventListener('click', () => {
    result.classList.add('is-waiting');
    document.getElementById('demo-instruction').textContent = '已选中文字，点击蓝色「翻译」按钮';
    document.querySelector('.toolbar-translate').focus({ preventScroll: true });
  });
  document.querySelector('.toolbar-translate').addEventListener('click', () => {
    // 静态首屏保留最终效果；主动重选才回到待翻译态，避免加载动画让人误以为选词会自动请求。
    result.classList.remove('is-waiting');
    resultAnimation?.cancel();
    if (!matchMedia('(prefers-reduced-motion: reduce)').matches) {
      resultAnimation = result.animate(
        [{ opacity: 0.3, transform: 'translateY(7px)' }, { opacity: 1, transform: 'none' }],
        { duration: 260, easing: 'ease-out' }
      );
    }
    document.getElementById('demo-instruction').textContent = '译文已在原文旁显示 · 此处为交互示意';
  });

  const scroller = document.querySelector('.page-scroll');
  const setupAccentPreview = () => {
    const screenshot = document.getElementById('app-screenshot');
    const preview = document.getElementById('accent-preview');
    const caption = document.getElementById('accent-caption');
    const buttons = [...document.querySelectorAll('.accent-switch [data-accent]')];
    const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
    const frameMs = 3600;
    const visibleRatio = 0.08;
    const canObserve = 'IntersectionObserver' in window;
    let current = 0;
    let timer;
    let inView = !canObserve;

    const show = (index) => {
      current = index;
      const { accent, src } = buttons[index].dataset;
      const label = buttons[index].textContent.trim();
      // v173：三张图固定同一浅色模式，只比较应用内真正切换的强调色。
      screenshot.src = src || `assets/img/main-${accent}.webp`;
      screenshot.alt = `Fast Translation ${label}强调色实机界面`;
      preview.dataset.accent = accent;
      caption.textContent = `${label} · 设置 → 强调色`;
      buttons.forEach((button, choice) => button.setAttribute('aria-pressed', String(choice === index)));
    };

    const schedule = () => {
      clearTimeout(timer);
      if (!inView || document.hidden || reducedMotion.matches) return;
      timer = setTimeout(() => {
        // 自动切换不打断阅读器；用户手动选色才读出当前说明。
        caption.setAttribute('aria-live', 'off');
        show((current + 1) % buttons.length);
        schedule();
      }, frameMs);
    };
    buttons.forEach((button, index) => button.addEventListener('click', () => {
      caption.setAttribute('aria-live', 'polite');
      show(index);
      schedule();
    }));
    if (canObserve) {
      // 在看预览时才轮播，离开页面或切后台不再切换、预加载图片。
      new IntersectionObserver(([entry]) => {
        inView = entry.isIntersecting && entry.intersectionRatio >= visibleRatio;
        schedule();
      }, { root: scroller, threshold: visibleRatio }).observe(preview);
    }
    document.addEventListener('visibilitychange', schedule);
    reducedMotion.addEventListener('change', schedule);
    schedule();
  };
  setupAccentPreview();

  const contact = document.getElementById('contact-dialog');
  if (typeof contact.showModal === 'function') {
    document.querySelectorAll('[data-contact]').forEach((link) => {
      link.setAttribute('aria-haspopup', 'dialog');
      link.setAttribute('aria-controls', contact.id);
      link.addEventListener('click', (event) => {
        // v172：保留原图链接，关闭脚本或用新标签打开时仍能查看二维码。
        if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        contact.showModal();
      });
    });
    contact.addEventListener('click', (event) => {
      if (event.target !== contact) return;
      const bounds = contact.getBoundingClientRect();
      if (event.clientX < bounds.left || event.clientX > bounds.right ||
          event.clientY < bounds.top || event.clientY > bounds.bottom) contact.close();
    });
  }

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

  const setupScrollReveal = () => {
    if (!('IntersectionObserver' in window)) return;
    const motion = matchMedia('(prefers-reduced-motion: reduce)');
    // v168：主题开关和问答按钮保持位置，避免入场位移让刚滚到这里的第一次点击落空。
    const scenes = {
      rise: '.contexts a, .section-heading > *, .speech-feature, .reading-feature, .interface-toolbar > span, .interface-notes, ' +
            '.center-heading, .plan, .plans-note, .download-option',
      left: '.capture-feature, .learning-copy, .faq-section > div:first-child, .download-intro',
      right: '.document-feature, .learning-visual',
      iris: '.app-preview img',
      fade: '.faq-list details'
    };
    const targets = Object.entries(scenes).flatMap(([effect, selector]) =>
      [...document.querySelectorAll(selector)].map((target) => {
        target.dataset.reveal = effect;
        return target;
      })
    );
    // v196：以正文可滚动区域作为观察边界，顶部裁切随导航实际高度变化。
    const entrance = new IntersectionObserver((entries) => {
      entries.forEach((entry) => {
        if (entry.isIntersecting && entry.intersectionRatio >= 0.1) entry.target.classList.add('is-visible');
      });
    }, { root: scroller, threshold: 0.1, rootMargin: '0px 0px -26px 0px' });
    const departure = new IntersectionObserver((entries) => {
      entries.forEach((entry) => {
        if (!entry.isIntersecting) entry.target.classList.remove('is-visible');
      });
    }, { root: scroller, rootMargin: '120px 0px' });
    targets.forEach((target) => {
      target.classList.add('scroll-reveal');
      const siblings = [...target.parentElement.children];
      const staggered = target.parentElement.matches('.contexts, .plans, .feature-grid, .learning-grid, .section-heading, .faq-list');
      target.style.setProperty('--reveal-delay', `${staggered ? Math.min(siblings.indexOf(target), 3) * 80 : 0}ms`);
    });
    const syncMotion = () => {
      entrance.disconnect();
      departure.disconnect();
      targets.forEach((target) => {
        target.classList.toggle('is-visible', motion.matches);
        if (!motion.matches) {
          entrance.observe(target);
          departure.observe(target);
        }
      });
    };
    motion.addEventListener('change', syncMotion);
    syncMotion();
  };
  setupScrollReveal();
})();
