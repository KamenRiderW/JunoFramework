// 可复用的小测组件：在 [data-quiz] 容器里放若干 .quiz-q，
// 每题有若干 button.quiz-opt[data-correct="true|false"]，可选 .quiz-explain 与 .quiz-score。
(function () {
  function initQuiz(root) {
    var questions = Array.prototype.slice.call(root.querySelectorAll('.quiz-q'));
    var scoreEl = root.querySelector('.quiz-score');
    var answered = 0;
    var correct = 0;

    questions.forEach(function (q) {
      var opts = Array.prototype.slice.call(q.querySelectorAll('.quiz-opt'));
      var explain = q.querySelector('.quiz-explain');

      opts.forEach(function (btn) {
        btn.addEventListener('click', function () {
          if (q.dataset.answered === '1') return;
          q.dataset.answered = '1';

          var isCorrect = btn.dataset.correct === 'true';
          answered += 1;
          if (isCorrect) correct += 1;

          opts.forEach(function (o) {
            o.disabled = true;
            if (o.dataset.correct === 'true') o.classList.add('is-correct');
          });
          if (!isCorrect) btn.classList.add('is-wrong');

          q.classList.add(isCorrect ? 'is-right' : 'is-wrong');
          if (explain) explain.hidden = false;

          if (scoreEl) {
            var done = answered === questions.length;
            var tail = '';
            if (done) {
              tail = correct === questions.length
                ? ' 全对，可以进第 2 课。'
                : ' 回看上面的卡片，再读一遍错的题也行。';
            }
            scoreEl.textContent = '已答 ' + answered + '/' + questions.length +
              ' · 答对 ' + correct + tail;
          }
        });
      });
    });
  }

  document.addEventListener('DOMContentLoaded', function () {
    Array.prototype.slice.call(document.querySelectorAll('[data-quiz]')).forEach(initQuiz);
  });
})();
