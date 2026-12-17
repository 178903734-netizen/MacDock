// Exercise the actual MiniCode client against a throwaway MacDock pipe.
// No model requests, native input, production settings or real grants.
const assert = require('node:assert/strict');
const { createIslandClient } = require(process.argv[2]);
const [pipe, keyPath] = process.argv.slice(3);
const sessionId = 'test-session-17820';
const command = { id: 'A', type: 'approval', text: 'Bash · 运行项目测试并生成报告？\ndotnet test' };
let stopped = false;
const directions = ['先检查布局', '再看动画', '只预览'];
const client = createIslandClient({
  pipeName: '\\\\.\\pipe\\' + pipe, keyPath,
  visibility(ready) {
    if (!ready) return;
    client.receive({ kind: 'island-state', current: sessionId, tasks: [
      { sessionId, turnId: 't1', label: '桌面交互优化', requests: [] },
      { sessionId: 'assistant', turnId: 'ta', label: '助理', requests: [command] }
    ] });
  },
  open: () => assert.fail('unexpected open'),
  giveBack(id, generation) {
    assert.equal(id, sessionId);
    assert.equal(generation, 8);
    assert.equal(directions.length, 0);
    client.state({ active: true, sessionId, generation: 8, handoff: true, returning: true });
    client.state({ active: true, sessionId, generation: 8 });
  },
  stop(id) { assert.equal(id, sessionId); stopped = true; },
  send(payload) {
    if (payload.kind === 'island-watch') return;
    if (payload.action === 'decision') {
      assert.equal(payload.requestId, 'A');
      assert.equal(payload.sessionId, 'assistant');
      assert.equal(payload.allow, true);
      client.receive({ kind: 'island-state', current: 'assistant', tasks: [
        { sessionId, turnId: 't1', label: '桌面交互优化', requests: [] }
      ] });
      client.state({ active: true, sessionId, generation: 7 });
      client.activity({ status: 'pending', action: 'type', sessionId, detail: { input: { text: 'PRIVATE' } } }, ['编辑器']);
    } else if (payload.action === 'steer') {
      assert.equal(payload.text, directions.shift());
      assert.equal(payload.sessionId, sessionId);
      assert.equal(payload.turnId, 't1');
      if (directions.length === 1) {
        client.activity({ status: 'pending', action: 'observe', sessionId }, ['编辑器']);
        setTimeout(() => client.state({ active: true, sessionId, generation: 8, handoff: true }), 280);
      }
    } else {
      assert.equal(payload.action, 'stop');
      assert.equal(payload.sessionId, sessionId);
      assert.ok(stopped);
      client.state({ active: false, reason: '用户停止' });
      client.confirm(sessionId, 'resume', '恢复此会话的电脑接管？允许后可操作所有应用，截图和控件文字可能发给模型。', new AbortController().signal)
        .then(ok => { assert.equal(ok, false); client.close(); process.exit(0); });
    }
  }
});
client.connect();
setTimeout(() => process.exit(2), 16000);
