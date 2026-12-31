const assert = require('node:assert/strict');
const test = require('node:test');
require('../extension/site-rules.js');
const R = globalThis.FTSiteRules;

function rule(host, fields) {
  const normalized = R.normalize({host, subdomains:false, mode:'manual',
    scope:'main', input:'replace', ...fields});
  assert.ok(normalized);
  return normalized;
}

test('inherited path exclusion wins over an exact domain allowance', () => {
  const rules = [
    rule('EXAMPLE.org.', {subdomains:true, denyPaths:['/docs/private']}),
    rule('dev.example.org', {allowPaths:['/docs', '/另一个页面/'], denyPaths:['/docs/drafts']})
  ];
  const blocked = path=>R.policy(rules, 'https://dev.example.org:9443'+path).pathBlocked;
  for (const path of ['/docs/private','/docs/private/a','/docs/drafts','/docset','/DOCS',
    '/docs/%70rivate','/docs%2Fprivate','/docs/#/docs/private','/docs/#!/docs/private',
    '/docs//private','/docs/b/../private','/docs/%252fprivate','/docs/#/other',
    '/docs/private/#/docs/intro']) assert.equal(blocked(path),true,path);
  for (const path of ['/docs','/docs/','/docs/privateer?x=/docs/private','/docs/a#anchor',
    '/另一个页面','/docs/#/docs/intro']) assert.equal(blocked(path),false,path);
  assert.equal(R.policy(rules,'https://fakeexample.org/docs/private').pathBlocked,false);
  assert.equal(R.policy(rules,'https://docs.example.org/docs/private').pathBlocked,true);
  assert.equal(R.policy(rules,'https://example.org/anywhere').pathBlocked,false);
});

test('legacy storage and bounded declarative syntax', () => {
  const old = rule('example.org');
  assert.deepEqual(old.bodySelectors,[]);
  assert.equal(R.policy([old],'https://example.org/').pathBlocked,false);
  const entry = rule('example.org', {allowPaths:['/with%20space','/中文'], bodySelectors:['main>.post','.info #title']});
  assert.deepEqual(R.normalize(entry),entry);
  assert.deepEqual(entry.bodySelectors,['.info #title','main > .post']);
  for (const invalid of ['#story:has(p)','nav, .ad','[data-id]','*', 'div + p', 'a:hover'])
    assert.equal(R.normalize({...old,bodySelectors:[invalid]}),null,invalid);
  for (const invalid of ['/a?draft','/a#draft','/a/*','example.org/path','/%ZZ','/%25','/%2a'])
    assert.equal(R.normalize({...old,allowPaths:[invalid]}),null,invalid);
  assert.equal(R.normalize({...old,excludeSelectors:Array(13).fill('.ad')}),null);
});
