/* Shared by the isolated player and the extension worker. No I/O. */
(() => {
  'use strict';
  const clean = s => typeof s === 'string' ? s.replace(/[\u0000-\u001f\u007f\u200b]+/g, ' ').replace(/\s+/g, ' ').trim() : '';
  const key = s => clean(s).normalize('NFKC').replace(/[\s\p{P}\p{S}]/gu, '').toLowerCase();
  // Provider text-language snapshot, 2026-12-31. Each row stores the internal ID, UI name, Google code, Microsoft code.
  // Google client translate_a/l and Microsoft Edge Translator languages?scope=translation.
  // Google Traditional Chinese is listed as a target and was also verified as a source on the same translation endpoint.
  const languageData=[
    ["aa","阿法尔语","aa",null],
    ["ab","阿布哈兹语","ab",null],
    ["ace","亚齐语","ace",null],
    ["ach","阿乔利语","ach",null],
    ["af","南非荷兰语","af","af"],
    ["ak","契维语","ak",null],
    ["alz","阿卢尔语","alz",null],
    ["am","阿姆哈拉语","am","am"],
    ["ar","阿拉伯语","ar","ar"],
    ["as","阿萨姆语","as","as"],
    ["av","阿瓦尔语","av",null],
    ["awa","阿瓦德语","awa","awa"],
    ["ay","艾马拉语","ay",null],
    ["az","阿塞拜疆语","az","az"],
    ["ba","巴什基尔语","ba","ba"],
    ["bal","俾路支语","bal",null],
    ["ban","巴厘语","ban",null],
    ["bbc","巴塔克托巴语","bbc",null],
    ["bci","巴乌雷语","bci",null],
    ["be","白俄罗斯语","be","be"],
    ["bem","奔巴语","bem",null],
    ["ber","塔马齐格特语（提非纳文）","ber",null],
    ["ber-Latn","塔马齐格特语","ber-Latn",null],
    ["bew","巴达维语","bew",null],
    ["bg","保加利亚语","bg","bg"],
    ["bho","博杰普尔语","bho","bho"],
    ["bik","比科尔语","bik",null],
    ["bm","班巴拉语","bm",null],
    ["bm-Nkoo","恩科语","bm-Nkoo",null],
    ["bn","孟加拉语","bn","bn"],
    ["bo","藏语","bo","bo"],
    ["br","布列塔尼语","br",null],
    ["brx","博多语",null,"brx"],
    ["bs","波斯尼亚语","bs","bs"],
    ["bts","巴塔克西马隆贡语","bts",null],
    ["btx","巴塔克卡罗语","btx",null],
    ["bua","布里亚特语","bua",null],
    ["ca","加泰罗尼亚语","ca","ca"],
    ["ce","车臣语","ce","ce"],
    ["ceb","宿务语","ceb","ceb"],
    ["cgg","奇加语","cgg",null],
    ["ch","查莫罗语","ch",null],
    ["chk","楚克语","chk",null],
    ["chm","草原马里语","chm",null],
    ["ckb","中库尔德语（索拉尼语）","ckb","ku"],
    ["cnh","哈卡钦语","cnh",null],
    ["co","科西嘉语","co",null],
    ["crh","克里米亚鞑靼语（西里尔文）","crh",null],
    ["crh-Latn","克里米亚鞑靼语（拉丁文）","crh-Latn",null],
    ["crs","塞舌尔克里奥尔语","crs",null],
    ["cs","捷克语","cs","cs"],
    ["cv","楚瓦什语","cv","cv"],
    ["cy","威尔士语","cy","cy"],
    ["da","丹麦语","da","da"],
    ["de","德语","de","de"],
    ["din","丁卡语","din",null],
    ["doi","多格拉语","doi","doi"],
    ["dov","恩敦贝语","dov",null],
    ["dsb","下索布语",null,"dsb"],
    ["dv","迪维希语","dv","dv"],
    ["dyu","迪尤拉语","dyu",null],
    ["dz","宗卡语","dz","dz"],
    ["ee","埃维语","ee",null],
    ["el","希腊语","el","el"],
    ["en","英语","en","en"],
    ["eo","世界语","eo",null],
    ["es","西班牙语","es","es"],
    ["es-MX","西班牙语（墨西哥）",null,"es-MX"],
    ["et","爱沙尼亚语","et","et"],
    ["eu","巴斯克语","eu","eu"],
    ["fa","波斯语","fa","fa"],
    ["ff","富拉尼语","ff",null],
    ["fi","芬兰语","fi","fi"],
    ["fil","菲律宾语","tl","fil"],
    ["fj","斐济语","fj","fj"],
    ["fo","法罗语","fo","fo"],
    ["fon","丰语","fon",null],
    ["fr","法语","fr","fr"],
    ["fr-CA","法语（加拿大）","fr-CA","fr-CA"],
    ["fur","弗留利语","fur",null],
    ["fy","弗里西语","fy",null],
    ["ga","爱尔兰语","ga","ga"],
    ["gaa","加语","gaa",null],
    ["gd","苏格兰盖尔语","gd",null],
    ["gl","加利西亚语","gl","gl"],
    ["gn","瓜拉尼语","gn",null],
    ["gom","贡根语","gom","gom"],
    ["gu","古吉拉特语","gu","gu"],
    ["gv","马恩岛语","gv",null],
    ["ha","豪萨语","ha","ha"],
    ["haw","夏威夷语","haw","haw"],
    ["he","希伯来语","iw","he"],
    ["hi","印地语","hi","hi"],
    ["hil","希利盖农语","hil",null],
    ["hmn","苗语","hmn",null],
    ["hne","恰蒂斯加尔语",null,"hne"],
    ["hr","克罗地亚语","hr","hr"],
    ["hrx","洪斯吕克语","hrx",null],
    ["hsb","上索布语",null,"hsb"],
    ["ht","海地克里奥尔语","ht","ht"],
    ["hu","匈牙利语","hu","hu"],
    ["hy","亚美尼亚语","hy","hy"],
    ["iba","伊班语","iba",null],
    ["id","印尼语","id","id"],
    ["ig","伊博语","ig","ig"],
    ["ikt","因纽纳敦语",null,"ikt"],
    ["ilo","伊洛卡诺语","ilo",null],
    ["is","冰岛语","is","is"],
    ["it","意大利语","it","it"],
    ["iu","因纽特语（音节文字）","iu","iu"],
    ["iu-Latn","因纽特语（拉丁文）","iu-Latn","iu-Latn"],
    ["ja","日语","ja","ja"],
    ["jam","牙买加土语","jam",null],
    ["jv","爪哇语","jw","jv"],
    ["ka","格鲁吉亚语","ka","ka"],
    ["kac","景颇语","kac",null],
    ["kek","凯克其语","kek",null],
    ["kg","刚果语","kg",null],
    ["kha","卡西语","kha","kha"],
    ["kk","哈萨克语","kk","kk"],
    ["kl","格陵兰语","kl",null],
    ["km","高棉语","km","km"],
    ["kmr","北库尔德语（库尔曼吉语）","ku","kmr"],
    ["kn","卡纳达语","kn","kn"],
    ["ko","韩语","ko","ko"],
    ["kr","卡努里语","kr",null],
    ["kri","塞拉利昂克里奥尔语","kri",null],
    ["ks","克什米尔语",null,"ks"],
    ["ktu","吉土巴语","ktu",null],
    ["kv","科米语","kv",null],
    ["ky","吉尔吉斯语","ky","ky"],
    ["la","拉丁语","la","la"],
    ["lb","卢森堡语","lb","lb"],
    ["lg","卢干达语","lg","lug"],
    ["li","林堡语","li",null],
    ["lij","利古里亚语","lij",null],
    ["lmo","伦巴第语","lmo",null],
    ["ln","林加拉语","ln","ln"],
    ["lo","老挝语","lo","lo"],
    ["lt","立陶宛语","lt","lt"],
    ["ltg","拉特加莱语","ltg",null],
    ["lua","奇卢伯语","lua",null],
    ["luo","卢奥语","luo","luo"],
    ["lus","米佐语","lus","lus"],
    ["lv","拉脱维亚语","lv","lv"],
    ["lzh","文言文",null,"lzh"],
    ["mad","马都拉语","mad",null],
    ["mag","摩揭陀语",null,"mag"],
    ["mai","迈蒂利语","mai","mai"],
    ["mak","望加锡语","mak",null],
    ["mam","玛姆语","mam",null],
    ["mfe","毛里求斯克里奥尔语","mfe",null],
    ["mg","马尔加什语","mg","mg"],
    ["mh","马绍尔语","mh",null],
    ["mi","毛利语","mi","mi"],
    ["min","米南语","min",null],
    ["mk","马其顿语","mk","mk"],
    ["ml","马拉雅拉姆语","ml","ml"],
    ["mn","蒙古语","mn",null],
    ["mn-Cyrl","蒙古语（西里尔文）",null,"mn-Cyrl"],
    ["mn-Mong","蒙古语（传统蒙古文）",null,"mn-Mong"],
    ["mni","梅泰语",null,"mni"],
    ["mni-Mtei","梅泰语（曼尼普尔语）","mni-Mtei",null],
    ["mr","马拉地语","mr","mr"],
    ["ms","马来语","ms","ms"],
    ["ms-Arab","马来语（爪夷文）","ms-Arab",null],
    ["mt","马耳他语","mt","mt"],
    ["mwr","马尔瓦迪语","mwr",null],
    ["mww","苗语",null,"mww"],
    ["my","缅甸语","my","my"],
    ["nb","挪威书面语",null,"nb"],
    ["ndc-ZW","恩道语","ndc-ZW",null],
    ["ne","尼泊尔语","ne","ne"],
    ["new","尼泊尔巴萨语","new",null],
    ["nhe","纳瓦特尔语（东部瓦斯特卡）","nhe",null],
    ["nl","荷兰语","nl","nl"],
    ["no","挪威语","no",null],
    ["nr","恩德贝莱语（南部）","nr",null],
    ["nso","北索托语","nso","nso"],
    ["nus","努尔语","nus",null],
    ["ny","齐切瓦语","ny","nya"],
    ["oc","奥克语","oc","oc"],
    ["om","奥罗莫语","om",null],
    ["or","奥迪亚语（奥利亚语）","or","or"],
    ["os","奥塞梯语","os",null],
    ["otq","克雷塔罗奥托米语",null,"otq"],
    ["pa","旁遮普语（果鲁穆奇文）","pa","pa"],
    ["pa-Arab","旁遮普语（沙木基文）","pa-Arab",null],
    ["pag","邦阿西楠语","pag",null],
    ["pam","邦板牙语","pam",null],
    ["pap","帕皮阿门托语","pap",null],
    ["pl","波兰语","pl","pl"],
    ["prs","达里语","fa-AF","prs"],
    ["ps","普什图语","ps","ps"],
    ["pt","葡萄牙语（巴西）","pt","pt"],
    ["pt-PT","葡萄牙语（葡萄牙）","pt-PT","pt-PT"],
    ["qu","克丘亚语","qu",null],
    ["rn","隆迪语","rn","run"],
    ["ro","罗马尼亚语","ro","ro"],
    ["rom","罗姆语","rom",null],
    ["ru","俄语","ru","ru"],
    ["rw","卢旺达语","rw","rw"],
    ["sa","梵语","sa","sa"],
    ["sah","雅库特语","sah",null],
    ["sat","桑塔利语（奥尔奇基文）","sat","sat"],
    ["sat-Latn","桑塔利语（拉丁文）","sat-Latn",null],
    ["scn","西西里语","scn",null],
    ["sd","信德语","sd","sd"],
    ["se","萨米语（北部）","se",null],
    ["sg","桑戈语","sg",null],
    ["shn","掸语","shn",null],
    ["si","僧伽罗语","si","si"],
    ["sk","斯洛伐克语","sk","sk"],
    ["sl","斯洛文尼亚语","sl","sl"],
    ["sm","萨摩亚语","sm","sm"],
    ["sn","修纳语","sn","sn"],
    ["so","索马里语","so","so"],
    ["sq","阿尔巴尼亚语","sq","sq"],
    ["sr","塞尔维亚语","sr",null],
    ["sr-Cyrl","塞尔维亚语 (西里尔文)",null,"sr-Cyrl"],
    ["sr-Latn","塞尔维亚语 (拉丁文)",null,"sr-Latn"],
    ["ss","斯瓦特语","ss",null],
    ["st","南索托语","st","st"],
    ["su","巽他语","su","su"],
    ["sus","苏苏语","sus",null],
    ["sv","瑞典语","sv","sv"],
    ["sw","斯瓦希里语","sw","sw"],
    ["szl","西里西亚语","szl",null],
    ["ta","泰米尔语","ta","ta"],
    ["tcy","图鲁语","tcy",null],
    ["te","泰卢固语","te","te"],
    ["tet","德顿语","tet","tet"],
    ["tg","塔吉克语","tg","tg"],
    ["th","泰语","th","th"],
    ["ti","提格里尼亚语","ti","ti"],
    ["tiv","蒂夫语","tiv",null],
    ["tk","土库曼语","tk","tk"],
    ["tlh-Latn","克林贡语（拉丁字母）",null,"tlh-Latn"],
    ["tlh-Piqd","克林贡语（pIqaD）",null,"tlh-Piqd"],
    ["tn","茨瓦纳语","tn","tn"],
    ["to","汤加语","to","to"],
    ["tpi","巴布亚皮钦语","tpi",null],
    ["tr","土耳其语","tr","tr"],
    ["trp","廓克博若克语","trp",null],
    ["ts","聪加语","ts",null],
    ["tt","鞑靼语","tt","tt"],
    ["tum","图姆布卡语","tum",null],
    ["ty","塔希提语","ty","ty"],
    ["tyv","图瓦语","tyv",null],
    ["udm","乌德穆尔特语","udm",null],
    ["ug","维吾尔语","ug","ug"],
    ["uk","乌克兰语","uk","uk"],
    ["ur","乌尔都语","ur","ur"],
    ["uz","乌兹别克语","uz","uz"],
    ["ve","文达语","ve",null],
    ["vec","威尼斯语","vec",null],
    ["vi","越南语","vi","vi"],
    ["war","瓦瑞语","war",null],
    ["wo","沃洛夫语","wo",null],
    ["xh","科萨语","xh","xh"],
    ["yi","意第绪语","yi",null],
    ["yo","约鲁巴语","yo","yo"],
    ["yua","尤卡坦玛雅语","yua","yua"],
    ["yue","粤语","yue","yue"],
    ["zap","萨巴特克语","zap",null],
    ["zh","简体中文","zh-CN","zh-Hans"],
    ["zh-Hant","繁體中文","zh-TW","zh-Hant"],
    ["zu","祖鲁语","zu","zu"]
  ];
  const mtNames=Object.freeze({en:'English',zh:'Chinese',ja:'Japanese',ko:'Korean',fr:'French',
    de:'German',es:'Spanish',ru:'Russian',pt:'Portuguese',it:'Italian'});
  const common=Object.keys(mtNames);
  const collator=new Intl.Collator('zh-CN');
  const languages=Object.freeze(Object.fromEntries(languageData.map(([code,label,google,microsoft])=>[code,
    Object.freeze({label,tag:code==='zh'?'zh-Hans':code,google,microsoft,mt:Object.hasOwn(mtNames,code)?mtNames[code]:null})])));
  const orderedLanguages=Object.entries(languages).sort(([a,left],[b,right])=>{
    const ia=common.indexOf(a),ib=common.indexOf(b);
    if(ia>=0||ib>=0)return (ia<0?common.length:ia)-(ib<0?common.length:ib);
    return collator.compare(left.label,right.label)||a.localeCompare(b);
  }).map(Object.freeze);
  const languageAliases=new Map();
  for(const [code,{tag,google,microsoft}] of orderedLanguages){
    for(const alias of [code,tag,google,microsoft].filter(Boolean)){
      const key=alias.toLowerCase(),previous=languageAliases.get(key);
      // ku 在两家服务指不同的库尔德语。平台只提供这个代码时，不能据此猜是哪种。
      languageAliases.set(key,previous===undefined||previous===code?code:'');
    }
  }
  for(const [alias,code] of Object.entries({'zh-hk':'zh-Hant','zh-mo':'zh-Hant','zh-sg':'zh','zh-yue':'yue',cmn:'zh',in:'id',ji:'yi'}))
    if(!languageAliases.has(alias))languageAliases.set(alias,code);
  const exactLanguage=code=>typeof code==='string'?languageAliases.get(code.toLowerCase().replaceAll('_','-'))||'':'';
  const isLanguage=code=>!!exactLanguage(code);
  function lookupLanguage(tag){
    const parts=tag.split('-');
    for(let n=parts.length;n>0;n--){
      const code=languageAliases.get(parts.slice(0,n).join('-'));
      if(code!==undefined)return code;
    }
  }
  function languageOfTag(tag){
    if(typeof tag!=='string'||tag.length>64)return '';
    const value=tag.trim().toLowerCase().replaceAll('_','-');
    if(!/^[a-z]{2,8}(?:-[a-z\d]{1,8})*$/.test(value))return '';
    // 厂商的确切代码优先。地区、书写变体或旧 ISO 代码再按标准别名匹配。
    const exact=languageAliases.get(value);
    if(exact!==undefined)return exact;
    let canonical=value;
    try{canonical=Intl.getCanonicalLocales(value)[0].toLowerCase();}catch{}
    return lookupLanguage(canonical)??lookupLanguage(value)??'';
  }
  function providerLanguage(provider,code,role='target'){
    if(code==='auto')return role==='source'&&['google','microsoft'].includes(provider)?'auto':null;
    const canonical=exactLanguage(code);
    if(!canonical)return null;
    const entry=languages[canonical];
    if(provider==='google'||provider==='microsoft')return entry[provider];
    if(provider==='ft')return entry.mt;
    if(provider==='pair'||provider===undefined)return canonical;
    return null;
  }
  function supportsLanguage(provider,code,role='target'){
    return code==='auto'&&(provider==='pair'||provider===undefined)?role==='source':!!providerLanguage(provider,code,role);
  }
  function languageOptions(provider,role='target'){
    return orderedLanguages.filter(([code])=>supportsLanguage(provider,code,role));
  }
  const defaultTarget=source=>['zh','zh-Hant'].includes(exactLanguage(source))?'en':'zh';
  const languageLabel=code=>code==='auto'?'自动识别':languages[exactLanguage(code)]?.label||'';
  const languageTag=code=>languages[exactLanguage(code)]?.tag||'';
  function pair(source,target=defaultTarget(source)){
    const from=source==='auto'?'auto':exactLanguage(source),to=exactLanguage(target);
    return from&&to&&from!==to?{source:from,target:to}:null;
  }
  function supportsPair(provider,source,target){
    const choice=pair(source,target);
    return !!choice&&supportsLanguage(provider,choice.source,'source')&&supportsLanguage(provider,choice.target);
  }
  function locationKey(href) {
    try {
      const u = new URL(href);
      if (u.protocol !== 'https:' || u.port) return '';
      if (u.hostname === 'www.tiktok.com') {
        const m=u.pathname.match(/^\/(?:[a-z]{2}(?:-[A-Za-z]{2,4})?\/)?@[\w.]{1,48}\/video\/([0-9]{12,24})\/?$/);
        return m?'t/'+m[1]:/^\/(?:[a-z]{2}(?:-[A-Za-z]{2,4})?(?:\/|$))?(?:(?:foryou|following|explore)\/?)?$/.test(u.pathname)?'t/feed':'';
      }
      if (u.hostname === 'www.youtube.com' && u.pathname === '/watch') {
        const id = u.searchParams.get('v');
        return /^[\w-]{11}$/.test(id) ? 'y/' + id : '';
      }
      if (u.hostname === 'www.bilibili.com') {
        const id = u.pathname.match(/^\/(?:[a-z]{2}(?:-[A-Za-z]+)?\/)?video\/(BV\w+|av\d+)\/?$/)?.[1];
        const p = u.searchParams.get('p') || '1';
        return id && /^\d{1,6}$/.test(p) && +p > 0 ? 'b/' + id + '/' + (+p) : '';
      }
    } catch {}
    return '';
  }
  function language(text) {
    if(typeof text!=='string')return '';
    const han = (text.match(/\p{Script=Han}/gu) || []).length;
    const latin = (text.match(/\p{Script=Latin}/gu) || []).length;
    if(text.match(/[\p{Script=Hiragana}\p{Script=Katakana}]/gu)?.length>=Math.max(1,latin/6))return 'ja';
    if(text.match(/\p{Script=Hangul}/gu)?.length>=Math.max(1,latin/4))return 'ko';
    if(text.match(/\p{Script=Cyrillic}/gu)?.length>=Math.max(1,latin/3))return 'ru';
    if(text.match(/\p{Script=Greek}/gu)?.length>=Math.max(1,latin/3))return 'el';
    if(text.match(/\p{Script=Hebrew}/gu)?.length>=Math.max(1,latin/3))return 'he';
    if(text.match(/\p{Script=Thai}/gu)?.length>=Math.max(1,latin/3))return 'th';
    if (han && han * 6 >= latin) return 'zh';
    if (latin >= 2) return 'en';
    return '';
  }
  const scriptChecks=new Map();
  function matchesSource(text,source){
    if(typeof text!=='string')return false;
    if(source==='auto')return /\p{Letter}/u.test(text);
    source=exactLanguage(source);
    if(!source)return false;
    if(source==='tlh-Piqd')return /[\uf8d0-\uf8ff]/u.test(text);
    const detected=language(text);
    if(detected===source)return true;
    if(source==='sr')return detected==='en'||detected==='ru';
    if(['zh-Hant','yue','lzh'].includes(source))return /\p{Script=Han}/u.test(text);
    if(source==='ja')return detected==='zh';
    if(['en','zh','ko','ru'].includes(source))return false;
    // 用户手选或平台标注的语言优先。这里只筛掉明显错字形，避免拒绝法语、西语或变体。
    if(!scriptChecks.has(source)){
      let check=/\p{Letter}/u;
      try{
        const script=new Intl.Locale(languageTag(source)).maximize().script;
        if(script)check=new RegExp('(?=\\p{Letter})\\p{Script_Extensions='+script+'}','u');
      }catch{}
      scriptChecks.set(source,check);
    }
    return scriptChecks.get(source).test(text)||!detected&&/\p{Letter}/u.test(text);
  }
  const isLine = t => !!t && t.length <= 360 && !/(登录.{0,8}(享|字幕)|解锁.{0,5}字幕|log ?in to (watch|view)|sign in to (watch|view)|[\[［]\d{2}[\]］])/i.test(t);
  function normalize(rows) {
    if (!Array.isArray(rows) || rows.length > 15000) return [];
    const out = [];
    for (const row of rows) {
      if (!Array.isArray(row)) continue;
      let [start, end, text] = row;
      text = clean(text);
      if (!Number.isFinite(start) || !Number.isFinite(end) || start < 0 ||
          end <= start || end - start > 90 || end > 86400 || !isLine(text)) continue;
      out.push({ start, end, text });
    }
    out.sort((a,b) => a.start - b.start || a.end - b.end);
    return out.filter((r,i) => !i || r.start !== out[i-1].start || r.text !== out[i-1].text);
  }
  function nextRow(rows, now) {
    let l=0, r=rows.length;
    while (l<r) {
      const m=(l+r)>>>1;
      if (rows[m].start<=now) l=m+1; else r=m;
    }
    return l;
  }
  function find(rows, now) {
    const l=nextRow(rows,now);
    // In an overlap, prefer the most recently started line.
    for (let j=l-1;j>=0 && rows[j].start >= now-90;j--) if (rows[j].end>now) return j;
    return -1;
  }
  function panelTime(label) {
    const parts = String(label).trim().split(':');
    if (parts.length<2 || parts.length>3 || !parts.every(p => /^\d{1,3}$/.test(p)) ||
        parts.slice(1).some(p => +p>=60)) return -1;
    return parts.reduce((s,p) => s*60 + Number(p),0);
  }
  function numbered(lines) {
    const prefix = hasNumericCitation(lines) ? '000000' : '0';
    return lines.length===1 ? lines[0] : lines.map((t,i) => '['+prefix+(i+1)+'] '+t).join('\n\n');
  }
  function hasNumericCitation(lines) {
    return lines.some(t => /[\[［]\d{1,4}[\]］]/u.test(t));
  }
  function split(raw, n, input = []) {
    if (typeof raw!=='string' || raw.length>12000 || !n || n>8) return null;
    if (n===1) return clean(raw) ? [clean(raw)] : null;
    // FT's MT service may fold line breaks. Require exactly one ordered numeric tag per input.
    const citations = hasNumericCitation(input);
    const marker = citations ? /[\[［](000000[0-9])[\]］]/gu : /[\[［]([0-9]{2})[\]］]/gu;
    const tags=Array.from(raw.matchAll(marker));
    if (tags.length!==n || clean(raw.slice(0,tags[0].index)) || tags.some((m,i)=>+m[1]!==i+1)) return null;
    const parts=tags.map((m,i)=>clean(raw.slice(m.index+m[0].length,tags[i+1]?.index??raw.length)));
    return parts.every(p=>p && (citations || !/[\[［]\d{1,4}[\]］]/u.test(p))) ? parts : null;
  }
  // At most one request is built at a time. Keep repeated positions separate.
  function batch(rows,index,at,rate,source,seen,width=4) {
    const out=[], unique=new Set();
    const horizon = at + Math.min(32, Math.max(14, 16*rate));
    for (let j=index;j>=0 && j<Math.min(index+8,rows.length);j++) {
      const row=rows[j];
      if (row.start>horizon) break;
      const t=row.text;
      if (seen(t) || unique.has(t) || !isLine(t) || !matchesSource(t,source)) continue;
      if (numbered([...out,t]).length>660) break;
      unique.add(t); out.push(t);
      if (out.length>=Math.max(1,Math.min(4,width))) break;
    }
    return out;
  }
  // 直连数组不需要编号。仅短轨预读全文件，长轨随播放速度扩大前瞻窗口。
  function directBatch(rows,index,at,rate,source,seen,bufferEnd=0) {
    const out=[], pending=new Set();
    const short=rows.length<=24 && rows.at(-1)?.end<=150;
    // 稳定播放时再补已缓冲的后文。即使站点预载了整部片，也只读最近两分钟。
    const ahead=Math.min(60,Math.max(25,28*rate));
    const horizon=short?Infinity:Math.max(at+ahead,Math.min(at+120,bufferEnd));
    let size=0;
    if(!Number.isInteger(index)||index<0||index>=rows.length)return out;
    // 先取当前句及后文。用户在短片中途开启时再补片头，回拖无需额外请求。
    const count=short?rows.length:Math.min(bufferEnd>at+ahead?64:48,rows.length-index);
    for(let step=0;step<count;step++) {
      const i=(index+step)%rows.length;
      const r=rows[i],t=r.text;
      if(r.start>horizon)break;
      // 平台译句按时码复用。同文缺口仍可独立送译，在线结果继续按原文去重。
      if(!isLine(t)||!matchesSource(t,source)||pending.has(t)||seen(t,i))continue;
      if(size+t.length>1600)break;
      out.push(t);pending.add(t);size+=t.length;
      if(out.length>=8)break;
    }
    return out;
  }
  // 只适用于视频直连。由后台记连续失败次数，重试仍检查授权并统计实际送译量。
  function retryDelay(reason,failures) {
    if(!['network','timeout','provider-temporary'].includes(reason))return 0;
    return failures===1?500:failures===2?1500:0;
  }
  const accountErrors=Object.freeze({
    auth:'请点击扩展图标登录 Fast Translation。',
    'quota-day':'本设备今日额度不足以完成本次翻译，请查看账号用量。',
    'quota-month':'本期共享额度不足以完成本次翻译，请查看账号用量。',
    budget:'FT 翻译服务今日用量已达上限，请稍后再试。',
    pending:'请求结果待确认，请先核对账号用量。',
    'already-processed':'此请求已处理，请在账号页核对用量。',
    'charged-format':'译文无法对齐，已保留原文。本批可能已扣量，已停止重试。'
  });
  function translationUnavailable(reason){
    return ['network','timeout','provider-denied','provider-http','provider-temporary','limit','format','retry-paused'].includes(reason);
  }
  const desktopCaptionHint='可在 Windows 客户端的「语音」页使用「标准翻译」或「实时同传」。';
  function videoDesktopFallback(info,captureStopped=false){
    if(!info?.active||info.display==='source')return '';
    const state=info.availability;
    // 等待、登录和播放限制有各自的提示，不把这些状态判成翻译失败。
    if(['waiting','disabled','short','login','ad','playback','fullscreen','pip','language','resume'].includes(state))return '';
    const unavailable=captureStopped||['absent','unreadable','unsupported'].includes(state)||
      ['track-read','unsupported'].includes(info.error)||translationUnavailable(info.error);
    return unavailable?desktopCaptionHint:'';
  }
  function pageKey(raw,ignoreAnchor=false) {
    try {
      const u=new URL(raw);
      if(!['http:','https:'].includes(u.protocol)||u.username||u.password||u.hostname==='chromewebstore.google.com')return '';
      const route=!ignoreAnchor||/^#(?:\/|!)/.test(u.hash)?u.hash:'';
      return 'page/'+u.origin+u.pathname+u.search+route;
    } catch{return '';}
  }
  // 只限制可复用的译文缓存。当前正在组装或显示的结果由调用方持有。
  function translationCache(maxEntries=1024,maxUnits=262144,valueLength=value=>value.length){
    const entries=new Map();
    let units=0;
    const remove=key=>{
      const entry=entries.get(key);
      if(!entry)return;
      entries.delete(key);
      units-=entry.units;
    };
    return {
      get size(){return entries.size;},
      get units(){return units;},
      has:key=>entries.has(key),
      get(key){
        const entry=entries.get(key);
        if(!entry)return undefined;
        entries.delete(key);
        entries.set(key,entry);
        return entry.value;
      },
      set(key,value){
        remove(key);
        const size=key.length+valueLength(value);
        if(maxEntries<1||size>maxUnits)return;
        while(entries.size>=maxEntries||units+size>maxUnits)remove(entries.keys().next().value);
        entries.set(key,{value,units:size});
        units+=size;
      },
      clear(){entries.clear();units=0;}
    };
  }
  async function sendContentMessage(message){
    // 重载扩展后，旧文档仍可能收到播放、切页或清理事件。Chrome 此时可能同步抛错。
    const runtime=globalThis.chrome?.runtime;
    if(!runtime?.id)return {ok:false,error:'off'};
    try{return await runtime.sendMessage(message);}
    catch(error){
      if(!runtime.id||error?.message==='Extension context invalidated.')return {ok:false,error:'off'};
      throw error;
    }
  }
  globalThis.FTCore=Object.freeze({clean,key,locationKey,languages,isLanguage,languageLabel,languageTag,languageOfTag,
    defaultTarget,pair,providerLanguage,supportsLanguage,supportsPair,languageOptions,
    language,matchesSource,isLine,normalize,find,nextRow,panelTime,numbered,split,batch,directBatch,retryDelay,
    accountErrors,translationUnavailable,desktopCaptionHint,videoDesktopFallback,pageKey,translationCache,sendContentMessage});
})();
