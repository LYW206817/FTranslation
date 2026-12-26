(() => {
  'use strict';

  // 无脚本时目录链接到四段完整正文。启用后共用一处演示区，保留原有场景锚点。
  const menu = document.querySelector('.scene-tabs');
  const tabs = [...menu.querySelectorAll('a')];
  const scenes = tabs.map((tab) => document.getElementById(tab.hash.slice(1)));
  const selectScene = (index) => {
    tabs.forEach((tab, i) => {
      tab.tabIndex = i === index ? 0 : -1;
      tab.setAttribute('aria-selected', String(i === index));
      scenes[i].inert = i !== index;
    });
  };
  const fromLink = () => tabs.findIndex((tab) => tab.hash === location.hash);
  const activate = (index) => {
    selectScene(index);
    // 从深链接进入再切换时，同步当前锚点，不滚动页面、不增加历史条目。
    if (fromLink() >= 0) history.replaceState(history.state, '', tabs[index].hash);
  };
  menu.setAttribute('role', 'tablist');
  tabs.forEach((tab, i) => {
    tab.setAttribute('role', 'tab');
    tab.setAttribute('aria-controls', scenes[i].id);
    scenes[i].setAttribute('role', 'tabpanel');
    scenes[i].setAttribute('aria-labelledby', tab.id);
    tab.addEventListener('click', (event) => {
      if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
      event.preventDefault();
      activate(i);
    });
    tab.addEventListener('keydown', (event) => {
      const destinations = {
        ArrowRight: (i + 1) % tabs.length,
        ArrowLeft: (i + tabs.length - 1) % tabs.length,
        Home: 0,
        End: tabs.length - 1,
        ' ': i
      };
      const index = destinations[event.key];
      if (!Number.isInteger(index)) return;
      event.preventDefault();
      activate(index);
      tabs[index].focus({ preventScroll: true });
    });
  });
  selectScene(Math.max(0, fromLink()));
  window.addEventListener('hashchange', () => {
    const index = fromLink();
    if (index >= 0) selectScene(index);
  });

  // 原文与翻译均取自本页，只有主动点击复制时才写入剪贴板。
  const passage = document.getElementById('passage');
  const result = document.getElementById('selection-result');
  const translate = document.getElementById('selection-translate');
  const copy = document.getElementById('selection-copy');
  const sourceCopy = document.getElementById('copy-sentence');
  const copyStatus = copy.querySelector('span');
  const lines = [...passage.querySelectorAll('[data-translation]')];
  let current = lines.findIndex((line) => line.classList.contains('selected-line'));

  const selectLine = (index) => {
    current = index;
    sourceCopy.querySelector('span').textContent = '复制原文';
    lines.forEach((line, i) => {
      line.classList.toggle('selected-line', i === index);
      line.setAttribute('aria-pressed', String(i === index));
    });
    copy.hidden = true;
    translate.hidden = false;
    result.textContent = '选好了，点「翻译」查看这句的意思。';
    result.classList.add('waiting');
  };
  lines.forEach((line, index) => {
    line.addEventListener('click', () => selectLine(index));
    line.disabled = false;
  });
  document.getElementById('change-sentence').addEventListener('click', () => {
    selectLine((current + 1) % lines.length);
  });
  translate.addEventListener('click', () => {
    result.textContent = lines[current].dataset.translation;
    result.classList.remove('waiting');
    translate.hidden = true;
    copy.hidden = false;
    copyStatus.textContent = '复制译文';
    copy.focus({ preventScroll: true });
  });
  const bindCopy = (button, getText) => {
    const status = button.querySelector('span');
    button.addEventListener('click', async () => {
      const text = getText();
      try {
        await navigator.clipboard.writeText(text);
        if (text === getText()) status.textContent = '已复制';
      } catch {
        if (text === getText()) status.textContent = '请手动复制';
      }
    });
  };
  bindCopy(sourceCopy, () => lines[current].textContent);
  bindCopy(copy, () => result.textContent);

  document.querySelectorAll('[data-compare]').forEach((stage) => {
    const options = stage.querySelectorAll('[data-view]');
    options.forEach((option) => option.addEventListener('click', () => {
      stage.dataset.compare = option.dataset.view;
      options.forEach((item) => item.setAttribute('aria-pressed', String(item === option)));
    }));
  });

  const notebook = document.getElementById('notebook');
  const savedEntry = document.getElementById('saved-entry');
  const save = document.getElementById('save-entry');
  const tip = document.querySelector('.notebook-tip');
  const review = document.getElementById('review');
  const prompt = document.getElementById('review-prompt');
  const answer = document.getElementById('review-answer');
  const feedback = document.getElementById('review-feedback');
  const reveal = document.getElementById('reveal-answer');
  const ratings = document.getElementById('review-ratings');
  const grades = [...ratings.querySelectorAll('button')];
  const next = document.getElementById('next-entry');
  const entries = [...notebook.querySelectorAll('a')];
  let selected;

  // 词本里的文字直接用作卡片正反面，不读写真实笔记、账号或复习进度。
  const showEntry = (entry) => {
    selected?.removeAttribute('aria-current');
    selected = entry;
    selected.setAttribute('aria-current', 'true');
    document.getElementById('review-type').textContent = entry.firstElementChild.textContent;
    prompt.textContent = entry.querySelector('strong').textContent;
    answer.textContent = entry.querySelector('small').textContent;
    answer.hidden = true;
    feedback.textContent = '';
    next.hidden = true;
    ratings.hidden = true;
    reveal.hidden = false;
    reveal.setAttribute('aria-expanded', 'false');
  };
  const focusCard = (entry) => {
    showEntry(entry);
    reveal.focus({ preventScroll: true });
    const bounds = review.getBoundingClientRect();
    const viewport = document.querySelector('.page-scroll').getBoundingClientRect();
    if (bounds.top < viewport.top || bounds.bottom > viewport.bottom) {
      review.scrollIntoView({ block: 'center' });
    }
  };
  showEntry(notebook.querySelector('li:not([hidden]) a'));
  entries.forEach((entry) => {
    entry.href = '#review';
    entry.addEventListener('click', (event) => {
      if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
      event.preventDefault();
      focusCard(entry);
    });
  });
  save.addEventListener('click', () => {
    const entry = savedEntry.querySelector('a');
    if (!savedEntry.hidden) {
      focusCard(entry);
      return;
    }
    savedEntry.hidden = false;
    save.querySelector('use').setAttribute('href', '#i-check');
    save.querySelector('span').textContent = '已存入 · 去复习';
    tip.textContent = '已保存 scatter。点选任意一条即可复习。';
    showEntry(entry);
  });
  reveal.addEventListener('click', () => {
    reveal.setAttribute('aria-expanded', 'true');
    reveal.hidden = true;
    answer.hidden = false;
    ratings.hidden = false;
    grades[0].focus({ preventScroll: true });
  });
  grades.forEach((grade, index) => {
    grade.disabled = false;
    grade.setAttribute('aria-keyshortcuts', String(index + 1));
    grade.addEventListener('click', () => {
      feedback.textContent = '你选了「' + grade.querySelector('span').textContent +
        '」 · ' + grade.querySelector('small').textContent + '再复习';
      ratings.hidden = true;
      next.hidden = false;
      next.focus({ preventScroll: true });
    });
  });
  next.addEventListener('click', () => {
    const available = entries.filter((entry) => !entry.closest('li').hidden);
    showEntry(available[(available.indexOf(selected) + 1) % available.length]);
    reveal.focus({ preventScroll: true });
  });
  // 空格沿用按钮的原生行为。数字键只在翻开后的评分区接管。
  ratings.addEventListener('keydown', (event) => {
    if (event.repeat || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    if (/^[1-4]$/.test(event.key)) {
      event.preventDefault();
      grades[Number(event.key) - 1].click();
    }
  });

  document.documentElement.classList.add('lessons-ready');
})();
