/* 收藏只来自结果卡的明确操作。内容页只能核对自己的选区，完整列表只提供给扩展页面。 */
const legacyReadingKey='ftReadingSaved';
const readingKey=()=>'ftReadingSaved.'+FTAccount.owner;
async function readingEntries(key){
  return (await chrome.storage.local.get(key))[key]||[];
}
async function importReading(generation){
  if(!FTAccount.matches(generation))return fail('off');
  const key=readingKey();
  const old=await readingEntries(legacyReadingKey);
  const current=await readingEntries(key);
  const ids=new Set(current.map(row=>row.key));
  const rows=current.concat(old.filter(row=>!ids.has(row.key)));
  if(rows.length>500||new Blob([JSON.stringify(rows)]).size>4*1024*1024)return fail('full');
  if(!FTAccount.matches(generation))return fail('off');
  // 同次写入带走旧数据，只有操作者明确选择的账号可以看到导入结果。
  await chrome.storage.local.set({[key]:rows,[legacyReadingKey]:[]});
  return {ok:true,count:rows.length-current.length};
}
async function updateReading(item,sender){
  const input=item.kind==='input';
  if(!input&&item.kind!=='page')return fail('bad');
  const tab=await chrome.tabs.get(sender.tab.id);
  if(tab.incognito)return fail('private');
  const run=await pageRun(tab.id,item.kind);
  if(!tab.active||!grantActive(run)||run.id!==item.id||run.lookup===false||!await match(run,sender,tab))
    return fail('off');
  const {source,target,text,translation}=item;
  if(source!==run.source||!core.supportsPair(run.provider,source,target)||!target||
    [text,translation].some(value=>typeof value!=='string'||!value.trim()||value.length>65536||
      !value.isWellFormed()||/[\u0000-\u0008\u000b-\u001f\u007f]/.test(value)))return fail('bad');
  const key=readingKey();
  const rows=await readingEntries(key);
  const index=rows.findIndex(row=>row.source===source&&row.target===target&&row.text===text&&row.translation===translation);
  if(item.op==='reading-saved')return {ok:true,saved:index!==-1};
  if(typeof item.saved!=='boolean')return fail('bad');
  if(item.saved!==(index!==-1)){
    if(item.saved){
      rows.unshift({key:crypto.randomUUID(),source,target,text,translation});
      // 控制本地占用，达到上限时保留已收藏的内容。
      if(rows.length>500||new Blob([JSON.stringify(rows)]).size>4*1024*1024)return fail('full');
    }else rows.splice(index,1);
    if(!grantActive(run))return fail('off');
    await chrome.storage.local.set({[key]:rows});
  }
  return {ok:true,saved:item.saved};
}
async function readingLibrary(m,s){
  if((s.tab?.incognito||m.tab&&(await chrome.tabs.get(m.tab)).incognito))return fail('private');
  const key=readingKey();
  const rows=await readingEntries(key);
  if(m.op==='reading-list')return {ok:true,rows};
  const index=rows.findIndex(row=>row.key===m.key);
  if(index!==-1){
    rows.splice(index,1);
    await chrome.storage.local.set({[key]:rows});
  }
  return {ok:true};
}
