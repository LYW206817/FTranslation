// 在首次绘制前恢复手选配色，存储不可用时沿用页面默认的经典蓝紫。
try {
  const tone = localStorage.getItem('ft-site-palette');
  if (['classic', 'bolt-lake', 'blue'].includes(tone)) {
    document.documentElement.dataset.siteTone = tone;
  }
} catch { /* 仅当前页切换 */ }
