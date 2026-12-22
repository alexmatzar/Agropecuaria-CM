// Run with node --test scripts/check-cloud-costs.mjs. No dependencies or network.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const html = readFileSync(new URL('../docs/cloud-costs.html', import.meta.url), 'utf8');
const model = html.match(/<script id="model">([\s\S]+?)<\/script>/)[1];
const { defaults, tiers, estimate } = runInNewContext(model+'\n;({defaults,tiers,estimate})');
const scenario = (n, options={}) => estimate({...defaults,...options}, tiers.find(t=>t.n===n));

test('The saved form opens with the documented defaults and works offline', () => {
  assert.doesNotMatch(html, /<script[^>]*\bsrc=|\bfetch\(|XMLHttpRequest/);
  for (const [key,value] of Object.entries(defaults)) {
    const field = html.split('id="'+key+'"')[1].split('</label>')[0];
    assert.equal(field.match(/value="([^"]+)"/)[1],String(value));
  }
});

test('Month 12 operating costs and included quotas are shared within one organization', () => {
  const rows = [1,10,100,1000].map(n=>scenario(n));
  assert.deepEqual(rows.map(r=>r.total.toFixed(2)), ['42.24','66.43','306.19','1124.95']);
  assert.deepEqual(rows.map(r=>r.supabase.toFixed(2)), ['25.00','30.00','78.25','362.96']);
  assert.deepEqual(rows.map(r=>r.pitr),[0,0,100,100]);
  assert.equal(rows[3].disk,337);
  assert.equal(rows[3].tickets,1560000);
  assert.equal(rows[3].users,4000);
  assert.equal(rows[3].ai,240);
  assert.ok(rows[3].storageCost>0 && rows[3].transferCost>0);
});

test('Pilot runway is cumulative and file and egress limits apply separately', () => {
  const r = scenario(1);
  assert.equal(r.free,true);
  assert.equal((r.database*1000).toFixed(2),'319.03');
  assert.equal(r.firstAlert,16);
  assert.equal(r.quotaMonth,21);
  assert.equal(scenario(1,{months:20}).free,true);
  assert.equal(scenario(1,{months:21}).free,false);
  assert.equal(scenario(1,{daily:120}).quotaMonth,11);
  assert.equal(scenario(1,{photos:15000}).free,false);
  assert.equal(scenario(1,{exports:'daily'}).free,false);
  assert.equal(scenario(1,{months:1}).tickets,r.tickets);
});

test('Polling and backup stress estimates use both network legs', () => {
  const before = scenario(1,{traffic:'current'});
  assert.equal(before.idle,2073600);
  assert.equal(before.free,false);
  assert.equal(scenario(1).idle,43200);
  assert.equal(scenario(1,{traffic:'current',schedule:'shift'}).free,true);
  assert.equal(scenario(1000,{traffic:'current'}).total.toFixed(2),'1561.37');
  assert.equal(scenario(1000,{exports:'daily'}).total.toFixed(2),'1908.04');
});

test('PITR and AI change infrastructure costs without changing sales or fees', () => {
  assert.equal(scenario(1,{prompts:0,pitr:'all'}).total,142);
  assert.equal(scenario(1,{prompts:0}).total,42);
  assert.equal(scenario(100,{pitr:'off'}).pitr,0);
  assert.equal(scenario(1,{daily:0}).tickets,0);
});
