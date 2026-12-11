// Copy buttons on code blocks, and heading anchors and an "on this page" list for docs pages.
(function () {
  function addCopyButton(container, pre) {
    var btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'copy-btn';
    btn.textContent = 'Copy';
    btn.addEventListener('click', function () {
      var text = pre.innerText.replace(/\n$/, '');
      navigator.clipboard.writeText(text).then(function () {
        btn.textContent = 'Copied';
        btn.classList.add('done');
        setTimeout(function () { btn.textContent = 'Copy'; btn.classList.remove('done'); }, 1500);
      });
    });
    container.appendChild(btn);
  }

  document.querySelectorAll('pre.copyable').forEach(function (pre) { addCopyButton(pre, pre); });
  document.querySelectorAll('.prose div.highlighter-rouge').forEach(function (div) {
    var pre = div.querySelector('pre');
    if (pre) { div.classList.add('copyable'); addCopyButton(div, pre); }
  });

  var toc = document.querySelector('.doc-nav .toc');
  var headings = document.querySelectorAll('.prose h2[id], .prose h3[id]');
  headings.forEach(function (h) {
    var label = h.textContent;
    var a = document.createElement('a');
    a.className = 'anchor';
    a.href = '#' + h.id;
    a.textContent = '#';
    a.setAttribute('aria-label', 'Link to this section');
    h.appendChild(a);

    if (toc) {
      var li = document.createElement('li');
      li.className = h.tagName.toLowerCase();
      var link = document.createElement('a');
      link.href = '#' + h.id;
      link.textContent = label;
      li.appendChild(link);
      toc.appendChild(li);
    }
  });
  if (toc && !toc.children.length) {
    var block = toc.closest('.toc-block');
    if (block) block.remove();
  }
})();
