/* FireFly 手动归档。列表只读，确认后按文件标识提交并读取实际移动进度。 */
(function () {
  'use strict';
  var F = window.FireFlyApp;
  if (!F || F.openArchive) return;
  var el = F.el, api = F.api, T = F.T;

  if (F.I18N) F.I18N.extend({
    'zh-TW': {
      '下载文件': '下載檔案',
      '文件名称': '檔案名稱',
      '类型': '類型',
      '大小': '大小',
      '全选': '全選',
      '取消': '取消',
      '返回': '返回',
      '确认': '確認',
      '已选中 {n} 个文件，共 {size}': '已選取 {n} 個檔案，共 {size}',
      '确认覆盖原文件？': '確認覆蓋原檔案？',
      '第 {n} 集移动后会覆盖媒体库中的原文件。': '第 {n} 集移動後會覆蓋媒體庫中的原檔案。',
      '归档进度': '歸檔進度',
      '正在归档': '正在歸檔',
      '归档完成': '歸檔完成',
      '归档未完成': '歸檔未完成',
      '正在重新读取归档进度…': '正在重新讀取歸檔進度…',
      '下载目录中没有匹配的剧集': '下載目錄中沒有符合的劇集',
      '每集只能选择一个版本': '每集只能選擇一個版本',
      '文件未下载完成': '檔案未下載完成',
      '此资源仍有下载任务': '此資源仍有下載任務',
      '文件已变化，请重新选择': '檔案已變更，請重新選擇',
    },
    'en': {
      '下载文件': 'Downloaded files',
      '文件名称': 'File name',
      '类型': 'Type',
      '大小': 'Size',
      '全选': 'Select all',
      '取消': 'Cancel',
      '返回': 'Back',
      '确认': 'Confirm',
      '已选中 {n} 个文件，共 {size}': '{n} files selected · {size}',
      '确认覆盖原文件？': 'Replace existing files?',
      '第 {n} 集移动后会覆盖媒体库中的原文件。': 'Moving episodes {n} will overwrite the original files in your library.',
      '归档进度': 'Import progress',
      '正在归档': 'Importing',
      '归档完成': 'Import complete',
      '归档未完成': 'Import incomplete',
      '正在重新读取归档进度…': 'Reconnecting to import progress…',
      '下载目录中没有匹配的剧集': 'No matching episodes in the download folder',
      '每集只能选择一个版本': 'Select one version per episode',
      '文件未下载完成': 'Download incomplete',
      '此资源仍有下载任务': 'This release has an active download',
      '文件已变化，请重新选择': 'Files changed. Select them again.',
    },
    'ja': {
      '下载文件': 'ダウンロードファイル',
      '文件名称': 'ファイル名',
      '类型': '種類',
      '大小': 'サイズ',
      '全选': 'すべて選択',
      '取消': 'キャンセル',
      '返回': '戻る',
      '确认': '確認',
      '已选中 {n} 个文件，共 {size}': '{n} 個のファイルを選択 · {size}',
      '确认覆盖原文件？': '元のファイルを上書きしますか？',
      '第 {n} 集移动后会覆盖媒体库中的原文件。': '第 {n} 話を移動するとライブラリの元のファイルが上書きされます。',
      '归档进度': '取り込み状況',
      '正在归档': '取り込み中',
      '归档完成': '取り込み完了',
      '归档未完成': '取り込み未完了',
      '正在重新读取归档进度…': '取り込み状況を再取得中…',
      '下载目录中没有匹配的剧集': 'ダウンロード先に該当するエピソードがありません',
      '每集只能选择一个版本': '各話につき1つのバージョンを選択してください',
      '文件未下载完成': 'ダウンロード未完了',
      '此资源仍有下载任务': 'このファイルはダウンロード中です',
      '文件已变化，请重新选择': 'ファイルが変更されました。再選択してください。',
    },
    'ko': {
      '下载文件': '다운로드 파일',
      '文件名称': '파일 이름',
      '类型': '유형',
      '大小': '크기',
      '全选': '전체 선택',
      '取消': '취소',
      '返回': '뒤로',
      '确认': '확인',
      '已选中 {n} 个文件，共 {size}': '파일 {n}개 선택 · {size}',
      '确认覆盖原文件？': '원본 파일을 덮어쓸까요?',
      '第 {n} 集移动后会覆盖媒体库中的原文件。': '{n}화를 이동하면 라이브러리의 원본 파일을 덮어씁니다.',
      '归档进度': '가져오기 진행률',
      '正在归档': '가져오는 중',
      '归档完成': '가져오기 완료',
      '归档未完成': '가져오기 미완료',
      '正在重新读取归档进度…': '진행률을 다시 읽는 중…',
      '下载目录中没有匹配的剧集': '다운로드 폴더에 일치하는 에피소드가 없습니다',
      '每集只能选择一个版本': '에피소드마다 한 버전만 선택하세요',
      '文件未下载完成': '다운로드 미완료',
      '此资源仍有下载任务': '이 파일은 다운로드 중입니다',
      '文件已变化，请重新选择': '파일이 변경되었습니다. 다시 선택하세요.',
    },
  });

  F.openArchive = function (request, season) {
    var title = el('h2', { text: T('归档') });
    var seasons = el('select', { 'aria-label': T('季'), onchange: draw });
    var rows = el('tbody');
    var all = el('input', { type: 'checkbox', onchange: selectAll });
    var count = el('span', { 'aria-live': 'polite' });
    var status = el('div', { role: 'status', text: T('正在检查…') });
    var submit = el('button', { class: 'ff-btn', text: T('归档'), onclick: run });
    var table = el('div', { class: 'ff-archive-list' }, [
      el('table', { 'aria-label': T('下载文件') }, [
        el('thead', {}, [el('tr', {}, ['文件名称', '类型', '大小'].map(function (label) {
          return el('th', { scope: 'col', text: T(label) });
        }))]), rows,
      ]),
    ]);
    var toolbar = el('div', { class: 'ff-archive-tools' }, [el('label', {}, [all, T('全选')]), count]);
    var dialog = el('dialog', { class: 'ff-archive', 'aria-label': T('归档') }, [
      el('header', {}, [title, seasons, el('button', { class: 'ff-archive-close', text: '×', 'aria-label': T('关闭'), onclick: close })]),
      status, table, toolbar,
      el('footer', {}, [el('button', { class: 'ff-btn ff-ghost', text: T('取消'), onclick: close }), submit]),
    ]);
    var files = [], choices = [], operationId;
    function close() { dialog.close(); }
    var checks = new AbortController();
    dialog.addEventListener('close', function () { checks.abort(); dialog.remove(); });
    seasons.hidden = table.hidden = toolbar.hidden = submit.disabled = true;
    document.body.appendChild(dialog);
    dialog.showModal();
    // 每集最多检查 90 秒，整季检查可能超过普通列表的 30 秒超时。
    var timeout = setTimeout(function () { checks.abort(); }, 90000 * 999 + 60000);
    api('POST', 'archive/files', Object.assign({ season: season }, request), { signal: checks.signal })
      .then(function (list) {
        title.textContent = list.title;
        operationId = list.operationId;
        files = list.files;
        if (list.error || !files.length) {
          status.textContent = T.server(list.error) || T('下载目录中没有匹配的剧集');
          return;
        }
        var numbers = Array.from(new Set(files.map(function (file) { return file.season; })));
        numbers.forEach(function (n) {
          seasons.appendChild(el('option', { value: n, text: T('第 {n} 季', { n: n }) }));
        });
        if (numbers.includes(season)) seasons.value = String(season);
        status.hidden = true;
        seasons.hidden = table.hidden = toolbar.hidden = false;
        draw();
      }).catch(function (err) {
        if (dialog.open) status.textContent = err.name === 'AbortError' ? T('归档未完成') : err.message;
      }).finally(function () { clearTimeout(timeout); });

    function draw() {
      rows.replaceChildren();
      choices = files.filter(function (file) { return file.season === Number(seasons.value); }).map(function (file) {
        var box = el('input', { type: 'checkbox', onchange: update });
        box.disabled = !!file.error;
        var name = el('span', { class: 'ff-archive-name', text: file.name, title: file.name });
        var label = el('label', {}, [box, el('span', { class: 'ff-archive-video', 'aria-hidden': 'true' }), name]);
        if (file.error) box.setAttribute('aria-description', T.server(file.error));
        var row = el('tr', { onclick: function (event) { if (!event.target.closest('label')) box.click(); } }, [
          el('td', {}, [label]),
          el('td', { text: file.name.split('.').pop().toLowerCase() }),
          el('td', { text: F.gb(file.size) }),
        ]);
        rows.appendChild(row);
        return { box: box, file: file };
      });
      table.scrollTop = 0;
      update();
    }
    function selectAll() {
      choices.forEach(function (c) { if (!c.box.disabled) c.box.checked = all.checked; });
      update();
    }
    function update() {
      var available = choices.filter(function (c) { return !c.box.disabled; }).length;
      var checked = choices.filter(function (c) { return c.box.checked; });
      var duplicate = new Set(checked.map(function (c) { return c.file.episode; })).size !== checked.length;
      var bytes = checked.reduce(function (sum, c) { return sum + c.file.size; }, 0);
      all.disabled = !available;
      all.checked = available > 0 && checked.length === available;
      all.indeterminate = !!checked.length && !all.checked;
      submit.disabled = !checked.length || duplicate;
      status.hidden = !duplicate;
      if (duplicate) status.textContent = T('每集只能选择一个版本');
      count.textContent = T('已选中 {n} 个文件，共 {size}', { n: checked.length, size: bytes ? F.gb(bytes) : '0 B' });
    }
    function run() {
      var selected = choices.filter(function (c) { return c.box.checked; }).map(function (c) { return c.file; });
      archiveSelection(Object.assign({ season: Number(seasons.value), operationId: operationId }, request), selected, close);
    }
  };

  function archiveSelection(request, files, close) {
    var conflicts = files.filter(function (f) { return f.conflict; });
    var title = el('h2', { text: T('确认覆盖原文件？') });
    var warning = el('p', { text: T('第 {n} 集移动后会覆盖媒体库中的原文件。', {
      n: conflicts.map(function (f) { return f.episode; }).join('、'),
    }) });
    var progress = el('progress', { 'aria-label': T('归档进度'), value: 0, max: files.length });
    var status = el('div', { role: 'status' });
    var back = el('button', { class: 'ff-btn ff-ghost', text: T('返回'), onclick: function () { modal.close(); } });
    var confirm = el('button', { class: 'ff-btn', text: T('确认'), onclick: start });
    var actions = el('footer', {}, [back, confirm]);
    var modal = el('dialog', { class: 'ff-archive ff-archive-confirm', 'aria-label': T('归档'),
      oncancel: function (event) { if (actions.hidden) event.preventDefault(); } },
      [title, warning, progress, status, actions]);
    modal.addEventListener('close', function () { modal.remove(); });
    document.body.appendChild(modal);
    modal.showModal();
    if (!conflicts.length) start();

    function showProgress(done) {
      progress.value = done;
      status.textContent = done + ' / ' + T('{n} 个文件', { n: files.length }) + ' · ' + Math.floor(done * 100 / files.length) + '%';
    }
    async function start() {
      warning.hidden = actions.hidden = true;
      title.textContent = T('正在归档');
      showProgress(0);
      var timer, polling = true;
      try {
        var id = request.operationId;
        var body = Object.assign(request, {
          files: files.map(function (f) { return f.id; }),
          overwrite: conflicts.map(function (f) { return f.id; }),
        });
        // 进度查询失败时保留上次读数，由归档请求给出最终结果。
        async function poll() {
          try {
            var data = await api('GET', 'archive/progress/' + id, undefined, { signal: AbortSignal.timeout(5000) });
            if (polling && data.completed > progress.value) showProgress(data.completed);
          } catch (err) {
            if (polling) status.textContent = T('正在重新读取归档进度…');
          }
          if (polling) timer = setTimeout(poll, 500);
        }
        timer = setTimeout(poll, 300);
        var report = await api('POST', 'archive/selected', body, { signal: AbortSignal.timeout(90000 * files.length + 60000) });
        showProgress(report.imported.length);
        if (report.error || report.imported.length !== files.length) {
          throw new Error(T.server(report.error) || T('归档未完成'));
        }
        title.textContent = T('归档完成');
        setTimeout(function () { modal.close(); close(); }, 650);
      } catch (err) {
        title.textContent = T('归档未完成');
        warning.textContent = err.message;
        warning.hidden = actions.hidden = false;
        confirm.hidden = true;
        back.textContent = T('关闭');
        modal.addEventListener('close', close, { once: true });
      } finally {
        polling = false;
        clearTimeout(timer);
      }
    }
  }

})();
