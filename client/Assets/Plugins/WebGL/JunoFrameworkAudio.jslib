// GameAudio 的 WebGL 部分：浏览器要玩家先点一下才出声。Unity 自己在 mousedown / touchstart 时恢复浏览器的音频
// （WEBAudio.audioContext.resume，另外每 400 毫秒重试一次），解锁之前播放的声音会排队、解锁时一起响。
// 这里告诉 GameAudio 现在能不能播：音频已经在跑，或者玩家已经按过一下（音频马上就会恢复，这时播的会在恢复的那一刻响）。
mergeInto(LibraryManager.library, {
  JunoFrameworkAudio_Init__deps: ['$WEBAudio'],
  JunoFrameworkAudio_Init: function () {
    if (Module.junoFrameworkAudio) return;
    var state = Module.junoFrameworkAudio = { gestured: false };
    var mark = function () { state.gestured = true; };
    ['pointerdown', 'mousedown', 'touchstart', 'touchend', 'keydown'].forEach(function (type) {
      window.addEventListener(type, mark, true);
    });
  },

  JunoFrameworkAudio_CanPlay__deps: ['$WEBAudio'],
  JunoFrameworkAudio_CanPlay: function () {
    if (typeof WEBAudio === 'undefined' || !WEBAudio.audioContext) return 1; // 拿不到浏览器音频的状态时当作能播（交给 Unity）
    if (WEBAudio.audioContext.state === 'running') return 1;
    return Module.junoFrameworkAudio && Module.junoFrameworkAudio.gestured ? 1 : 0;
  }
});
