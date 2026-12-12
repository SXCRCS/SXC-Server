document.addEventListener('DOMContentLoaded', () => {
  if (!['localhost', '127.0.0.1', '[::1]'].includes(location.hostname)) return;
  const root = document.createElement('div');
  document.body.prepend(root);
  const panel = root.attachShadow({mode:'open'});
  panel.innerHTML = `
    <style>
      :host{font:15px/1.6 system-ui;color:#203046}
      header{display:flex;align-items:center;gap:18px;justify-content:space-between;padding:12px 5%;background:#eff5fc;border-bottom:1px solid #ccd9e9}
      b{font-size:17px}button,input,select{font:inherit;padding:8px 14px;border-radius:6px;box-sizing:border-box}
      button{cursor:pointer;background:#fff;border:1px solid #b9c8d8;color:#203046}
      button:disabled{opacity:.55;cursor:default}header button,[type=submit]{background:#a52a25;color:white;border:none}
      dialog{width:min(420px,80vw);border:0;border-radius:14px;color:inherit;padding:25px}
      dialog::backdrop{background:#13234188}label{display:block;margin:14px 0 5px}
      input,select{width:100%;border:1px solid #acbbcc}footer{display:flex;gap:12px;justify-content:flex-end;margin-top:20px}
      p{color:#72431d}output{display:block;overflow-wrap:anywhere;margin-top:10px}
    </style>
    <header><b>调度内核 · 本机模拟环境</b><button>模拟环境一键重置</button></header>
    <dialog aria-labelledby="title"><form>
      <b id="title">重置模拟环境</b>
      <label for="mode">重置范围</label>
      <select id="mode"><option value="kernel">仅重置内核，保留待派任务</option><option value="full">完整模拟重置，清除 RMS 任务和指令</option></select>
      <p>请先确认模拟车辆已停稳且空载。操作会暂停取单、备份数据、清理内核运行记录并重启内核。两种模式都保留地图、设备配置和 WCS 任务。</p>
      <label for="token">立库管理员登录令牌（Token）</label><input id="token" type="password" autocomplete="off" placeholder="使用 Sessions 登录接口返回的令牌" required>
      <label for="confirm"></label><input id="confirm" autocomplete="off" required>
      <output role="status" aria-live="polite"></output>
      <footer><button type="button">取消</button><button type="submit" disabled>确认重置</button></footer>
    </form></dialog>`;
  const el = s => panel.querySelector(s);
  const dialog = el('dialog'), form = el('form'), mode = el('select'), token = el('#token'),
        confirm = el('#confirm'), result = el('output'), submit = el('[type=submit]'), cancel = el('footer button');
  const phrase = () => mode.value === 'full' ? '完整重置' : '重置内核';
  let busy = false;
  function update() {
    submit.disabled = busy || !token.value.trim() || confirm.value !== phrase();
  }
  function change() {
    confirm.value = '';
    el('[for=confirm]').textContent = '请输入“' + phrase() + '”确认操作';
    result.textContent = '';
    update();
  }
  el('header button').onclick = () => {
    form.reset();
    mode.disabled = token.disabled = confirm.disabled = false;
    cancel.textContent = '取消';
    change();
    dialog.showModal();
  };
  mode.onchange = change;
  form.oninput = update;
  dialog.oncancel = e => { if (busy) e.preventDefault(); };
  dialog.onclose = () => form.reset();
  cancel.onclick = () => dialog.close();
  form.onsubmit = async e => {
    e.preventDefault();
    if (busy || submit.disabled) return;
    busy = true;
    cancel.disabled = mode.disabled = token.disabled = confirm.disabled = submit.disabled = true;
    result.textContent = '正在备份和重置，请勿重复操作…';
    let done = false;
    try {
      const response = await fetch('/api/kernel/reset', {
        method:'POST', headers:{'Content-Type':'application/json', Token:token.value.trim()},
        body:JSON.stringify({mode:mode.value, confirmation:confirm.value})
      });
      const data = await response.json().catch(() => ({}));
      done = data.committed || data.Committed || response.ok;
      const backup = data.backup || data.Backup;
      result.textContent = (data.message || data.Message || ({401:'登录令牌无效或已过期。',403:'仅允许本机立库管理员操作。',404:'模拟重置未开启。'}[response.status] || '请核对服务日志。')) +
        (backup ? ' 备份架构为 ' + backup : '');
    } catch {
      result.textContent = '连接中断，结果未知。请先核对服务日志和数据库备份。';
      done = true;
    } finally {
      busy = cancel.disabled = false;
      token.value = confirm.value = '';
      cancel.textContent = '关闭';
      mode.disabled = token.disabled = confirm.disabled = done;
      update();
    }
  };
});
