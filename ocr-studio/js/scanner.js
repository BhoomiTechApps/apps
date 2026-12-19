/* OCR Studio: scan straight from a scanner connected to this computer.
 * Preview the page, drag a box over the part to scan, press Scan. Talks to the
 * scanner bridge (scanner-bridge/) on 127.0.0.1. The scan is loaded exactly as
 * if it had been chosen as a file. */
/* global handleFileSelect, showToast, lucide */
(function () {
	'use strict';
	var BASE = 'http://127.0.0.1:8765';
	var $ = function (id) { return document.getElementById(id); };
	var busy = false, hasScanner = false, previewUrl = null;
	var sel = null; // { x, y, w, h } as fractions of the bed, or null for the whole bed

	function status(msg) { $('scanStatus').textContent = msg; }

	function setBusy(b) {
		busy = b;
		$('scanGo').disabled = b || !hasScanner;
		$('scanPrev').disabled = b || !hasScanner;
		$('scanRefresh').disabled = b;
		$('scanAll').disabled = b;
	}

	async function call(path, opts, ms) {
		var ctl = new AbortController();
		var t = setTimeout(function () { ctl.abort(); }, ms || 20000);
		try {
			var res = await fetch(BASE + path, Object.assign({ signal: ctl.signal }, opts || {}));
			if (!res.ok) {
				var m = 'Scanner error';
				try { m = (await res.json()).error || m; } catch (e) { /* ignore */ }
				throw new Error(m);
			}
			return res;
		} finally { clearTimeout(t); }
	}

	function q(extra) {
		return '?device=' + encodeURIComponent($('scanDevice').value) + '&mode=' + $('scanMode').value + (extra || '');
	}

	function drawSel() {
		var el = $('scanSel');
		if (!sel) { el.hidden = true; $('scanArea').value = 'Whole scanner bed'; return; }
		el.hidden = false;
		el.style.left = sel.x * 100 + '%'; el.style.top = sel.y * 100 + '%';
		el.style.width = sel.w * 100 + '%'; el.style.height = sel.h * 100 + '%';
		var im = $('scanImg');
		var pct = function (v) { return Math.round(v * 100); };
		$('scanArea').value = 'Selected area (' + pct(sel.w) + '% × ' + pct(sel.h) + '% of the bed)';
		void im;
	}

	window.scanSelectAll = function () { sel = null; drawSel(); };

	// Drag on the preview to choose the area.
	function initDrag() {
		var stage = $('scanStage'), start = null;
		var pt = function (e) {
			var r = stage.getBoundingClientRect();
			return { x: Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)), y: Math.max(0, Math.min(1, (e.clientY - r.top) / r.height)) };
		};
		stage.addEventListener('pointerdown', function (e) {
			start = pt(e);
			stage.setPointerCapture(e.pointerId);
		});
		stage.addEventListener('pointermove', function (e) {
			if (!start) return;
			var p = pt(e);
			sel = { x: Math.min(start.x, p.x), y: Math.min(start.y, p.y), w: Math.abs(p.x - start.x), h: Math.abs(p.y - start.y) };
			drawSel();
		});
		var end = function () {
			if (!start) return;
			start = null;
			if (sel && (sel.w < 0.02 || sel.h < 0.02)) sel = null; // a click, not a drag
			drawSel();
		};
		stage.addEventListener('pointerup', end);
		stage.addEventListener('pointercancel', end);
	}

	window.refreshScanners = async function () {
		if (busy) return;
		var s = $('scanDevice');
		s.innerHTML = '';
		hasScanner = false;
		setBusy(true);
		status('Looking for scanners…');
		try {
			var list = await (await call('/devices', null, 60000)).json();
			list.forEach(function (d) {
				var o = document.createElement('option');
				o.value = d.id; o.textContent = d.name || d.id;
				s.appendChild(o);
			});
			hasScanner = list.length > 0;
			status(hasScanner ? 'Place the page on the scanner, press Preview, drag a box over the part to scan, then press Scan.'
				: 'No scanner found. Check it is switched on and connected, then press the refresh button.');
		} catch (e) {
			status(e.name === 'AbortError' || e instanceof TypeError
				? 'The scanner program is not running. Start scanner-bridge/start-scanner-bridge.bat (Windows) or run python3 scanner_bridge.py (Linux/macOS), leave it open, then press the refresh button.'
				: e.message);
		}
		setBusy(false);
	};

	window.previewScan = async function () {
		if (busy || !hasScanner) return;
		setBusy(true);
		status('Previewing…');
		try {
			var blob = await (await call('/scan' + q('&dpi=75'), { method: 'POST' }, 120000)).blob();
			if (previewUrl) URL.revokeObjectURL(previewUrl);
			previewUrl = URL.createObjectURL(blob);
			$('scanImg').src = previewUrl;
			$('scanEmpty').hidden = true;
			$('scanStage').hidden = false;
			sel = null; drawSel();
			status('Drag a box over the part of the page to scan, or press Scan for the whole bed.');
		} catch (e) {
			status(e.name === 'AbortError' ? 'The preview took too long.' : 'Preview failed: ' + e.message);
		}
		setBusy(false);
	};

	window.openScanner = function () {
		var d = $('scanDialog');
		if (!d.open) d.showModal();
		window.refreshScanners();
	};

	window.scanNow = async function () {
		if (busy || !hasScanner) return;
		setBusy(true);
		status('Scanning… this can take up to a minute at high resolution.');
		try {
			var r = sel ? '&x=' + sel.x.toFixed(4) + '&y=' + sel.y.toFixed(4) + '&w=' + sel.w.toFixed(4) + '&h=' + sel.h.toFixed(4) : '';
			var blob = await (await call('/scan' + q('&dpi=' + $('scanDpi').value + r), { method: 'POST' }, 240000)).blob();
			var p = function (n) { return String(n).padStart(2, '0'); };
			var n = new Date();
			var name = 'scan-' + n.getFullYear() + p(n.getMonth() + 1) + p(n.getDate()) + '-' + p(n.getHours()) + p(n.getMinutes()) + p(n.getSeconds()) + '.png';
			var file = new File([blob], name, { type: 'image/png' });
			$('scanDialog').close();
			await handleFileSelect({ files: [file] });
			showToast('Scan loaded. Press Start OCR when the page looks right.', undefined, 'ok');
		} catch (e) {
			status(e.name === 'AbortError' ? 'The scan took too long. Try a lower resolution.' : 'Scan failed: ' + e.message);
		}
		setBusy(false);
	};

	$('scanDialog').addEventListener('close', function () {
		if (previewUrl) { URL.revokeObjectURL(previewUrl); previewUrl = null; }
		$('scanStage').hidden = true; $('scanEmpty').hidden = false; sel = null; drawSel();
	});
	initDrag();
	if (window.lucide) lucide.createIcons();
}());
