import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const html = readFileSync(new URL('../csharp/ui/index.html', import.meta.url), 'utf8');
const script = html.split('<script>')[1].split('</script>')[0];
const tick = () => new Promise(resolve => setImmediate(resolve));

// 直接执行内嵌脚本。请求与计时器由测试调度，能重现旧轮询晚于保存完成的情况。
async function page(){
  const elements = new Map();
  function element(){
    const classes = new Set(), listeners = [];
    return {
      style:{}, dataset:{}, value:'', innerHTML:'', textContent:'', disabled:false,
      classList:{
        toggle:(k, on) => on ? classes.add(k) : classes.delete(k),
        contains:k => classes.has(k), add:k => classes.add(k), remove:k => classes.delete(k),
      },
      addEventListener(name, fn){ if (name === 'input') listeners.push(fn); },
      input(value){ this.value = value; for (const fn of listeners) fn(); },
      querySelectorAll:() => [], appendChild(){}, setAttribute(){},
    };
  }
  for (const match of html.matchAll(/\bid="([^"]+)"/g)) elements.set('#' + match[1], element());
  const get = id => elements.get('#' + id);
  const services = ['default', 'LT'].map(v => Object.assign(element(), {dataset:{v}}));
  get('segService').querySelectorAll = () => services;
  const logScopes = ['user','service'].map(scope => Object.assign(element(), {dataset:{scope}}));
  get('logScope').querySelectorAll = () => logScopes;
  const state = {
    host:'127.0.0.1:80', username:'1234567890', service:'default', online:false, info:{},
    cfg:{interval:30, notify:{}}, events:[], app_version:'1.3.2', daemon:true, daemon_pid:21,
  };
  let activePage = 'connect';
  const routes = new Map([['/api/status', () => structuredClone(state)]]);
  const context = vm.createContext({
    URLSearchParams, location:{search:''}, sessionStorage:{getItem(){},setItem(){}},
    window:{addEventListener(){}}, document:{querySelector:s =>
      s === '.nav-item.active' ? {dataset:{page:activePage}} : elements.get(s),
      querySelectorAll:s => s === '#logScope button' ? logScopes : [],
      addEventListener(){}, createElement:element, getElementById:get},
    setTimeout(fn, ms){ if (ms <= 1000) queueMicrotask(fn); }, clearTimeout(){}, setInterval(){},
    async fetch(url, opt){
      const body = opt.body ? JSON.parse(opt.body) : null;
      const result = await routes.get(url.split('?')[0])?.(body, url);
      return {json:() => result ?? {}};
    },
  });
  vm.runInContext(script, context);
  await tick();
  assert.equal(get('inUser').value, state.username);
  return {get, state, routes, services, logScopes, load:context.load, loadSvc:context.loadSvc,
    loadLog:context.loadLog, setActivePage:page => { activePage = page; }, open:context.openUpdateDialog};
}

test('轮询保留多字段草稿，提交期间的新密码不会被清空', async () => {
  const {get, routes, services, load} = await page();
  get('inUser').input('test-two');
  get('inHost').input('127.0.0.1:81');
  get('inInterval').input('77');
  services[1].onclick();
  await load(); await load();
  assert.equal(get('inInterval').value, '77');
  let finish, submitted;
  routes.set('/api/connect', data => new Promise(resolve => { submitted = data; finish = resolve; }));
  const save = get('btnConnect').onclick();
  assert.equal(submitted.username, 'test-two');
  assert.equal(submitted.host, '127.0.0.1:81');
  assert.equal(submitted.service, 'LT');
  get('inUser').input('test-three');
  get('inPass').input('new-synthetic');
  finish({ok:true});
  await save;
  assert.equal(get('inUser').value, 'test-three');
  assert.equal(get('inPass').value, 'new-synthetic');
});

test('保存失败保留输入，成功后的迟到轮询不能覆盖新值', async () => {
  const {get, state, routes, load} = await page();
  get('inInterval').input('77');
  routes.set('/api/config', () => ({ok:false}));
  await get('btnSaveAuto').onclick();
  assert.equal(get('inInterval').value, '77');
  let finish;
  routes.set('/api/status', () => new Promise(resolve => { finish = resolve; }));
  const old = load();
  routes.set('/api/status', () => state);
  routes.set('/api/config', () => { state.cfg.interval = 77; return {ok:true}; });
  const save = get('btnSaveAuto').onclick();
  finish({...state, cfg:{interval:30}});
  await save;
  await old;
  assert.equal(Number(get('inInterval').value), 77);
});

test('通知并发切换只提交变化字段，乱序完成不互相覆盖', async () => {
  const {get, routes, state, load} = await page();
  const pending = [];
  routes.set('/api/config', data => new Promise(resolve => {
    pending.push({data, finish(){ Object.assign(state.cfg.notify, data.notify); resolve({ok:true}); }});
  }));
  const first = get('swNotifyUpdate').onclick(), second = get('swNotifyMaintenance').onclick();
  assert.deepEqual(pending.map(p => p.data.notify), [{update:false}, {maintenance:false}]);
  pending[1].finish(); await second; await load();
  assert.ok(get('swNotifyUpdate').classList.contains('pending'));
  pending[0].finish(); await first; await load();
  assert.equal(get('swNotifyUpdate').classList.contains('on'), false);
  assert.equal(get('swNotifyMaintenance').classList.contains('on'), false);
});

test('仅明确在线时隐藏失败事件，最近成功取 kind 或 auth_at', async () => {
  const {get, state, load} = await page();
  state.last_error = {msg:'请检查账号'};
  state.events = [{kind:'login_ok', t:123}, {kind:'blocked', msg:'需要人工处理', t:456}];
  for (const online of [false,null,true]){
    state.online = online; await load();
    assert.equal(get('loginErrWarn').style.display, online ? 'none' : 'flex');
    assert.equal(get('evtBar').innerHTML.includes('需要人工处理'), !online);
    assert.notEqual(get('monLast').textContent, '—');
  }
  state.events = []; state.auth_at = 789; await load();
  assert.notEqual(get('monLast').textContent, '—');
});

test('服务页以 SCM 为准，已安装可管理，查询失败不冒充未安装', async () => {
  const {get, routes, loadSvc} = await page();
  routes.set('/api/service/status', () => ({installed:true, supported:true, running:false, start_type:'manual'}));
  await loadSvc();
  assert.equal(get('page-svc').classList.contains('locked'), false);
  assert.equal(get('svcRun').textContent, '已停止');
  assert.equal(get('svcStartType').textContent, '手动');
  assert.equal(get('svcPid').textContent, '—');
  assert.equal(get('btnSvcStart').style.display, 'inline-flex');
  routes.set('/api/service/status', () => ({installed:true, running:true, start_type:'auto', pid:42}));
  await loadSvc();
  assert.equal(get('svcPid').textContent, 42);
  assert.equal(get('btnSvcStart').style.display, 'none');
  routes.set('/api/service/status', () => { throw Error('unavailable'); });
  await loadSvc();
  assert.equal(get('svcRun').textContent, '状态未知');
  assert.equal(get('btnSvcUninstall').disabled, true);
});

test('更新失败、无需更新、暂时断连均可关闭；只有明确回执才显示重启', async () => {
  const {get, open, routes} = await page();
  routes.set('/api/update/install', () => ({id:'test'}));
  for (const status of ['error','no_update','unknown','restarting']){
    let attempts = 0;
    routes.set('/api/task', () => {
      if (++attempts === 1 || status === 'unknown') throw Error('offline');
      return {status, output:status === 'restarting' ? '正在重启' : '模拟结果'};
    });
    await open({latest:'2.0.0'});
    await get('updateNow').onclick();
    assert.ok(attempts >= 2);
    assert.equal(get('updateMask').dataset.busy, '');
    assert.equal(get('updateLater').disabled, false);
    assert.equal(get('updateModalStatus').textContent.includes('重启'), status === 'restarting');
    if (status === 'error' || status === 'unknown') assert.equal(get('updateNow').disabled, false);
    get('updateLater').onclick();
    assert.equal(get('updateMask').classList.contains('show'), false);
  }
});

test('状态轮询合并进行中的请求，并显示后台探测态', async () => {
  const {get, state, routes, load} = await page();
  state.online = null;
  state.probe_pending = true;
  await load();
  assert.equal(get('stateText').textContent, '正在检测…');
  assert.equal(get('stNet').textContent, '检测中');

  let count = 0, active = 0, peak = 0, release;
  routes.set('/api/status', () => new Promise(resolve => {
    count++; active++; peak = Math.max(peak, active);
    release = value => { active--; resolve(value); };
  }));
  const first = load();
  await tick();
  const second = load();
  await tick();
  assert.equal(count, 1, '同一时刻只允许一个 /api/status 请求');
  release({...state, probe_pending:false, online:true});
  await tick();
  assert.equal(count, 2, '运行期间的手动刷新最多排队一次');
  release({...state, probe_pending:false, online:true});
  await Promise.all([first, second]);
  assert.equal(peak, 1, '状态请求不能并行堆积');
});

test('日志只在状态页加载，并按选中的日志来源读取', async () => {
  const {get, routes, logScopes, load, setActivePage} = await page();
  let requested = '';
  routes.set('/api/log', (_, url) => {
    requested = new URL(url, 'http://localhost').searchParams.get('scope');
    return {ok:true, scope:requested, text:requested + ' log'};
  });
  await load();
  assert.equal(requested, '', '其他页面不应轮询日志');
  setActivePage('status');
  await load();
  assert.equal(requested, 'user');
  assert.equal(get('logBox').textContent, 'user log');
  logScopes[1].onclick();
  await tick();
  assert.equal(requested, 'service');
  assert.equal(get('logBox').textContent, 'service log');
});
