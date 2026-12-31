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

  // 各轮播共用可见性和计时规则，各自记住用户是否暂停。
  const quiet = matchMedia('(prefers-reduced-motion: reduce)');
  function createRotation({toggle, target, advance, showState, onSuspend}) {
    const scroller = document.querySelector('.page-scroll');
    // 轮播共用页面上的间隔。旧版缓存页面没有该属性时也不能以零延迟循环。
    const interval = Number(scroller.dataset.rotationMs) || 3000;
    const threshold = .4;
    const progress = toggle.querySelector('.playback-progress');
    let enabled = false;
    let visible = false;
    let timer, ring;

    const schedule = () => {
      clearTimeout(timer);
      ring?.cancel();
      if (!visible || document.hidden) {
        onSuspend?.();
        return;
      }
      if (!enabled) return;
      if (!quiet.matches && progress.animate) {
        ring = progress.animate([{strokeDashoffset:1}, {strokeDashoffset:0}],
          {duration:interval, easing:'linear', fill:'forwards'});
      }
      timer = setTimeout(() => {
        if (document.hidden || !visible || !enabled) return;
        advance();
        schedule();
      }, interval);
    };
    const setPlaying = (play) => {
      enabled = play;
      showState(play);
      toggle.classList.toggle('playing',play);
      schedule();
    };
    const pause = () => { if (enabled) setPlaying(false); };
    toggle.hidden = false;
    toggle.addEventListener('click', () => setPlaying(!enabled));
    document.addEventListener('visibilitychange', schedule);
    quiet.addEventListener?.('change', pause);
    const visibility = (inView) => {
      if (visible === inView) return;
      visible = inView;
      schedule();
    };
    // 临时离屏不改变用户的播放选择。回来后从头计满一轮阅读时间。
    if ('IntersectionObserver' in window) {
      const observer = new IntersectionObserver(entries => {
        visibility(entries[entries.length - 1].intersectionRatio >= threshold);
      }, {root:scroller, threshold});
      observer.observe(target);
    } else {
      const update = () => {
        const box = target.getBoundingClientRect();
        const view = scroller.getBoundingClientRect();
        const height = Math.min(box.bottom,view.bottom) - Math.max(box.top,view.top);
        visibility(box.height > 0 && height >= threshold * box.height);
      };
      scroller.addEventListener('scroll', update, {passive:true});
      window.addEventListener('resize', update);
      update();
    }
    setPlaying(!quiet.matches);
    return {pause, schedule};
  }

  const sceneToggle = document.getElementById('scene-playback');
  if (sceneToggle) {
    const section = menu.closest('#features');
    const {pause, schedule} = createRotation({
      toggle: sceneToggle,
      target: document.getElementById('scene-pages'),
      advance() {
        const current = scenes.findIndex(scene => !scene.inert);
        selectScene((current + 1) % scenes.length);
      },
      showState(playing) {
        const label = playing ? '暂停场景轮播' : '播放场景轮播';
        sceneToggle.setAttribute('aria-label',label);
        sceneToggle.title = label;
      }
    });
    const interacting = event => {
      if (!sceneToggle.contains(event.target) && event.target.closest('a, button, input, #prism')) pause();
    };
    section.addEventListener('click', interacting, true);
    section.addEventListener('focusin', interacting);
    section.addEventListener('pointerdown', event => {
      if (event.target.closest('#prism,input[type="range"]') || event.pointerType === 'mouse') interacting(event);
    });
    section.addEventListener('input', pause);
    menu.addEventListener('keydown', pause);
    window.addEventListener('hashchange', () => { if (fromLink() >= 0) schedule(); });
  }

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
  // 页码、目录、评分共用同一份条目。归档版没有翻页控件，仍然显示完整词本。
  const book = review.closest('.practice');
  const stage = book.querySelector('.page-turn');
  const available = () => entries.filter(entry => !entry.parentElement.hidden);
  const count = review.querySelector('.review-count');
  const more = book.querySelector('#index-more');
  const pageSize = 3;
  let selected;
  let stopPlayback = () => {};
  let endTurn = () => {};

  // 只在换页的一瞬间取纸面副本。副本没有 ID、焦点和事件，真实操作始终留在原页上。
  function surface(node) {
    const copy = node.cloneNode(true);
    for (const el of [copy, ...copy.querySelectorAll('[id]')]) {
      if (!el.id) continue;
      el.classList.add('print-' + el.id);
      el.removeAttribute('id');
    }
    for (const el of copy.querySelectorAll('[aria-live],[role="status"]')) {
      el.removeAttribute('aria-live');
      el.removeAttribute('role');
    }
    if (node === review) {
      copy.querySelector('.review-count').className = 'print-count';
    } else if (answer.hidden) {
      copy.classList.add('concealed');
    }
    return copy;
  }

  const single = matchMedia('(max-width: 820px)');
  const highContrast = matchMedia('(forced-colors: active)');
  function startTurn(step) {
    endTurn();
    if (!stage || !step || quiet.matches || highContrast.matches || document.hidden || !stage.animate) return;
    const rect = review.getBoundingClientRect();
    if (rect.bottom < 0 || rect.top > innerHeight) return;

    const mobile = single.matches;
    const backwards = step < 0;
    const index = notebook.parentElement;
    const leaf = stage.querySelector('.turn-leaf');
    const under = stage.querySelector('.page-under');
    const oldRight = surface(review);
    const oldLeft = mobile ? null : surface(index);
    // 前翻时旧题在纸张正面，新目录在背面。后翻时反放同一段运动，保留旧题作底页。
    return () => {
      if (backwards || !mobile) under.replaceChildren(backwards ? oldRight : oldLeft);
      const front = backwards ? surface(review) : oldRight;
      leaf.replaceChildren(front);
      if (!mobile) leaf.append(backwards ? oldLeft : surface(index));
      stage.classList.toggle('backwards', backwards);
      stage.hidden = false;
      const motion = {
        duration: mobile ? 360 : 550, easing: 'cubic-bezier(.35,.09,.39,.97)',
        direction: backwards ? 'reverse' : 'normal', fill: 'both'
      };
      const flip = leaf.animate([
        {transform:'rotateY(0deg) skewY(0deg)'},
        {transform:'rotateY(-42deg) skewY(-2deg)', offset: mobile ? .46 : .26},
        ...(mobile ? [{transform:'rotateY(-90deg) skewY(0deg)'}] : [
          {transform:'rotateY(-127deg) skewY(1.6deg)', offset:.69},
          {transform:'rotateY(-180deg) skewY(0deg)'}
        ])
      ], motion);
      const shadow = stage.querySelector('.page-shadow').animate([
        {transform:'scaleX(1)',opacity:0},
        {transform:'scaleX(.76)',opacity:.83,offset:mobile ? .47 : .26},
        {transform:'scaleX(.04)',opacity:0,offset:mobile ? 1 : .52},
        ...(mobile ? [] : [{transform:'scaleX(-.76)',opacity:.84,offset:.78},{transform:'scaleX(-1)',opacity:0}])
      ],motion);
      endTurn = () => {
        flip.onfinish = null;
        flip.cancel();
        shadow.cancel();
        stage.hidden = true;
        leaf.replaceChildren();
        under.replaceChildren();
        endTurn = () => {};
      };
      flip.onfinish = endTurn;
    };
  }

  function numberPages(rows) {
    const at = rows.indexOf(selected);
    count.textContent = (at + 1) + ' / ' + rows.length;
    if (!more) return;
    const group = Math.floor(at / pageSize);
    rows.forEach((entry,i) => entry.parentElement.classList.toggle('outside-spread',Math.floor(i / pageSize) !== group));
    more.hidden = rows.length <= pageSize;
    if (more.hidden) return;
    more.textContent = group ? '← 前三条' : '后 ' + (rows.length - pageSize) + ' 条 →';
  }

  const showEntry = (entry, step, automatic = false) => {
    if (!automatic) stopPlayback();
    const rows = available();
    const turn = startTurn(selected && selected !== entry ? step || rows.indexOf(entry) - rows.indexOf(selected) : 0);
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
    numberPages(rows);
    turn?.();
  };
  const move = (step, automatic = false) => {
    const rows = available();
    const at = (rows.indexOf(selected) + step + rows.length) % rows.length;
    showEntry(rows[at], step, automatic);
  };
  const focusQuestion = () => {
    reveal.focus({ preventScroll: true });
    const bounds = review.getBoundingClientRect();
    const viewport = document.querySelector('.page-scroll').getBoundingClientRect();
    if (bounds.top < viewport.top || bounds.bottom > viewport.bottom) {
      review.scrollIntoView({ block: 'center' });
    }
  };
  const focusCard = (entry) => {
    showEntry(entry);
    focusQuestion();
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
  // 读音和释义仅供这句本地讲义演示。以原形保存，去重后直接回到复习。
  const dictionary = [
    {word:'light', inflected:'light', sound:'/laɪt/', senses:[['n.','光，光线'],['adj.','轻的，明亮的']],forms:'lights · lighter · lightest', row:document.getElementById('light-entry')},
    {word:'scatter', inflected:'scatters', sound:'/ˈskætə/', senses:[['v.','使分散，撒开；散射'],['n.','分散，散射']],forms:'scatters · scattered · scattering', row:savedEntry},
    {word:'direction', inflected:'directions', sound:'/dəˈrekʃən/', senses:[['n.','方向，方位'],['n.','指示，说明']],forms:'direction · directions', row:document.getElementById('direction-entry')}
  ];
  let chosen;
  const el = s=>document.querySelector(s);
  const sentence=el('.entry-example');
  const setSaved = ()=>{
    const saved=!chosen.row.hidden;
    save.querySelector('use').setAttribute('href', saved?'#i-check':'#i-bookmark');
    save.querySelector('span').textContent=saved?'已存入 · 去复习':'存入示例词本';
  };
  if (stage) {
    const prevPage = document.getElementById('review-prev');
    const nextPage = document.getElementById('review-next');
    const toggle = document.getElementById('book-playback');
    const face = review.querySelector('.flashcard-face');
    // 手机目录在题目上方，等复习页进入视野后再计时。自动翻页不移动焦点或反复播报。
    const rotation = createRotation({
      toggle,
      target: review,
      advance: () => move(1,true),
      showState(playing) {
        toggle.querySelector('span').textContent = playing ? '暂停翻页' : '自动翻页';
        face.setAttribute('aria-live',playing ? 'off' : 'polite');
      },
      onSuspend: () => endTurn()
    });
    stopPlayback = rotation.pause;
    window.addEventListener('resize',()=>endTurn(),{passive:true});
    quiet.addEventListener?.('change',()=>endTurn());
    highContrast.addEventListener?.('change',()=>{endTurn();stopPlayback();});
    const interact = event => {
      if (!toggle.contains(event.target)) stopPlayback();
    };
    book.addEventListener('focusin',interact);
    book.addEventListener('click',interact,true);
    book.addEventListener('pointerdown',event=>{
      if (event.pointerType === 'mouse' && event.button === 0) interact(event);
    });
    prevPage.addEventListener('click',()=>move(-1));
    nextPage.addEventListener('click',()=>move(1));
    more.addEventListener('click',()=>{
      const rows = available();
      const back = rows.indexOf(selected) >= pageSize;
      showEntry(rows[back ? 0 : pageSize],back ? -1 : 1);
    });
    book.addEventListener('keydown',event=>{
      if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.defaultPrevented) return;
      if (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft') return;
      event.preventDefault();
      if (event.repeat) return;
      move(event.key === 'ArrowRight' ? 1 : -1);
      focusQuestion();
    });

    // 只认明显横划。点按钮、双指缩放和纵向滚动交给浏览器处理。
    let drag = null;
    review.addEventListener('pointerdown',event=>{
      if (!event.isPrimary || event.button !== 0 || event.target.closest('a,button')) {
        drag = null;
        return;
      }
      drag = {id:event.pointerId,x:event.clientX,y:event.clientY};
      review.setPointerCapture(event.pointerId);
    });
    // 横向操作刚开始就暂停，避免用户手指尚未松开就翻页。纵向滚动不触发。
    review.addEventListener('pointermove',event=>{
      if (event.pointerId !== drag?.id) return;
      const dx = Math.abs(event.clientX - drag.x);
      if (dx >= 12 && dx > Math.abs(event.clientY - drag.y) * 1.5) stopPlayback();
    },{passive:true});
    review.addEventListener('lostpointercapture',()=>{drag = null;});
    review.addEventListener('pointerup',event=>{
      if (event.pointerId !== drag?.id) return;
      const dx = event.clientX - drag.x, dy = event.clientY - drag.y;
      drag = null;
      if (Math.abs(dx) < 44 || Math.abs(dx) < Math.abs(dy) * 1.5) return;
      move(dx < 0 ? 1 : -1);
    });
  }
  function lookup(item) {
    chosen=item;
    sentence.querySelectorAll('button').forEach((button,index)=>button.setAttribute('aria-pressed',String(dictionary[index]===item)));
    el('.entry-title strong').textContent=item.word;
    el('.entry-title span').textContent=item.sound;
    el('.entry-forms').textContent=item.forms;
    el('.dictionary-sheet').dataset.word=item.word;
    el('.entry-definitions').querySelectorAll('div').forEach((line,i)=>{
      line.querySelector('dt').textContent=item.senses[i][0];
      line.querySelector('dd').textContent=item.senses[i][1];
    });
    setSaved();
  }
  sentence.replaceChildren('Blue ');
  dictionary.forEach((item,index)=>{
    const button=document.createElement('button');
    button.type='button';
    button.textContent=item.inflected;
    button.addEventListener('click',()=>lookup(item));
    sentence.append(button,[' ',' in all ','.'][index]);
  });
  lookup(dictionary[1]);
  const lookupArea = sentence.closest('.lookup');
  const sheet = sentence.closest('.dictionary-sheet');
  const wordToggle = sceneToggle.cloneNode(true);
  wordToggle.id = 'word-playback';
  wordToggle.setAttribute('aria-controls', sheet.id);
  lookupArea.querySelector('.entry-intro').append(wordToggle);
  const words = createRotation({
    toggle: wordToggle,
    target: sheet,
    advance() {
      lookup(dictionary[(dictionary.indexOf(chosen) + 1) % dictionary.length]);
    },
    showState(playing) {
      const label = playing ? '暂停单词轮播' : '播放单词轮播';
      wordToggle.title = label;
      wordToggle.setAttribute('aria-label', label);
      sheet.querySelector('.entry-title').setAttribute('aria-live', playing ? 'off' : 'polite');
    }
  });
  // 在点词或收藏前暂停，避免按下和抬起之间换成另一个词。
  const holdWord = event => {
    if (!wordToggle.contains(event.target) && event.target.closest('a,button')) words.pause();
  };
  lookupArea.addEventListener('pointerdown', holdWord, true);
  lookupArea.addEventListener('focusin', holdWord);
  lookupArea.addEventListener('click', holdWord, true);
  el('#selection a[href="#words"]')?.addEventListener('click', event => {
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    words.pause();
    lookup(dictionary[1]);
  });
  save.addEventListener('click',()=>{
    const entry=chosen.row.querySelector('a');
    if(!chosen.row.hidden)return focusCard(entry);
    if (stage) chosen.row.classList.add('outside-spread');
    chosen.row.hidden=false;
    setSaved();
    tip.textContent=stage ? '已存入 '+chosen.word+'，刷新后重置。' : '已保存 '+chosen.word+'。点选任意一条即可复习。';
    showEntry(entry);
  });
  reveal.addEventListener('click', () => {
    stopPlayback();
    endTurn();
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
      stopPlayback();
      feedback.textContent = '你选了「' + grade.querySelector('span').textContent +
        '」 · ' + grade.querySelector('small').textContent + '再复习';
      ratings.hidden = true;
      next.hidden = false;
      next.focus({ preventScroll: true });
    });
  });
  next.addEventListener('click', () => {
    move(1);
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
