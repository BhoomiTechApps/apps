/* OCR Studio: join lines when the recognised text is placed in the text box.
 * The engine breaks the text at the end of every printed line. With Join lines
 * on, each paragraph is put in the box as one run of text: the single line
 * breaks become spaces and the paragraph breaks (blank lines) stay.
 * The raw lines are kept for the page bundle (recognised.txt). Training lines
 * need one text line per printed line, so switch Join lines off for pages you
 * want to export as training lines. The choice is remembered on each device. */
(function () {
	'use strict';
	var KEY = 'ocr-studio:join-lines';

	function enabled() {
		try { return localStorage.getItem(KEY) !== '0'; } catch (e) { return true; }
	}

	function join(text) {
		return String(text).replace(/\r\n?/g, '\n')
			.split(/\n[ \t\u00a0]*\n[\s\u00a0]*/)
			.map(function (p) { return p.replace(/[ \t\u00a0]*\n[ \t\u00a0]*/g, ' ').trim(); })
			.filter(function (p) { return p.length; })
			.join('\n\n');
	}

	window.osJoinOcr = function (raw) { return enabled() ? join(raw) : raw; };

	function paint() {
		var b = document.getElementById('joinBtn');
		if (!b) return;
		var on = enabled();
		b.setAttribute('aria-pressed', on ? 'true' : 'false');
		b.title = on ? 'Join lines is ON: recognised text is put in the box as paragraphs. Click to keep every printed line (needed for training lines).'
			: 'Join lines is OFF: the box keeps one line per printed line. Click to join the lines of each paragraph.';
	}

	window.toggleJoinLines = function () {
		try { localStorage.setItem(KEY, enabled() ? '0' : '1'); } catch (e) { /* ignore */ }
		paint();
		var changed = window.osReflow ? window.osReflow() : false;
		if (window.showToast) {
			showToast((enabled() ? 'Join lines is on.' : 'Join lines is off.') +
				(changed ? ' The text was reshaped.' : ' It applies the next time OCR runs.'), undefined, 'info');
		}
	};

	document.addEventListener('DOMContentLoaded', paint);
}());
