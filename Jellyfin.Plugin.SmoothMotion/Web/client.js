// Adds "60 fps (interpolated)" to the video player's quality list.
//
// The list can only hand a bitrate back to the player, so the choice is a bitrate whose last four
// digits mark it (see InterpolationRequest.cs). Picking it restarts the video at the same position
// through the player's own quality change, and the player keeps it for later videos like any
// other quality; picking Auto or another bitrate turns it off.
(function () {
    'use strict';

    if (window.SmoothMotionClientLoaded) {
        return;
    }
    window.SmoothMotionClientLoaded = true;

    // 20 Mbps, the bitrate the web client offers for 1080p, with the marker in its last four digits.
    const MARKER = 20006060;
    // Bitrates only the video quality list offers; the audio list shares none of them.
    const VIDEO_BITRATES = ['120000000', '80000000', '60000000', '40000000', '20000000', '15000000', '10000000',
        '8000000', '6000000', '4000000', '3000000', '720000', '420000'];
    // Where the web client keeps the chosen bitrate: inside and outside the home network.
    const SAVED_BITRATES = ['maxbitrate-Video-true', 'maxbitrate-Video-false'];
    const DONE = 'data-smoothmotion';
    const isChinese = (document.documentElement.lang || navigator.language || '').toLowerCase().indexOf('zh') === 0;
    const label = isChinese ? '60 帧（补帧）' : '60 fps (interpolated)';

    // Whether the server has a worker set up: null until it has answered, which happens once per page load.
    let enabled = null;
    let waiting = null;

    function whenEnabled(callback) {
        if (enabled !== null) {
            if (enabled) {
                callback();
            }
            return;
        }
        if (waiting) {
            waiting.push(callback);
            return;
        }
        if (!window.ApiClient) {
            return;
        }
        waiting = [callback];
        window.ApiClient.getJSON(window.ApiClient.getUrl('SmoothMotion/Status')).then(function (status) {
            enabled = !!(status && status.Enabled);
        }, function () {
            enabled = false;
        }).then(function () {
            const callbacks = waiting;
            waiting = null;
            if (enabled) {
                callbacks.forEach(function (queued) {
                    queued();
                });
            }
        });
    }

    function isActive() {
        return SAVED_BITRATES.some(function (key) {
            try {
                return window.localStorage.getItem(key) === String(MARKER);
            } catch (error) {
                return false;
            }
        });
    }

    // Every item carries a check icon; the sheet hides it on all but the selected one.
    function setChecked(item, checked) {
        const icon = item.querySelector('.actionsheetMenuItemIcon');
        if (icon) {
            icon.style.visibility = checked ? '' : 'hidden';
        }
    }

    function isChecked(item) {
        const icon = item.querySelector('.actionsheetMenuItemIcon');
        return !!icon && icon.style.visibility !== 'hidden';
    }

    function addChoice(sheet) {
        const items = Array.prototype.slice.call(sheet.querySelectorAll('.actionSheetMenuItem[data-id]'));
        const ids = items.map(function (item) {
            return item.getAttribute('data-id');
        });
        if (!ids.some(function (id) { return VIDEO_BITRATES.indexOf(id) >= 0; })) {
            return;
        }
        const template = items.filter(function (item) {
            return item.getAttribute('data-id') !== '0';
        })[0];
        if (!template) {
            return;
        }

        const choice = template.cloneNode(true);
        choice.setAttribute('data-id', String(MARKER));
        const text = choice.querySelector('.actionSheetItemText');
        if (text) {
            text.textContent = label;
        }
        const aside = choice.querySelector('.actionSheetItemAsideText');
        if (aside) {
            aside.remove();
        }

        const active = isActive();
        if (active) {
            // The player marks the bitrate at or below the saved one, and ignores a pick of the marked
            // item as no change. Moving that item's value by one makes picking it turn 60 fps off.
            items.filter(isChecked).forEach(function (item) {
                setChecked(item, false);
                item.setAttribute('data-id', String(Number(item.getAttribute('data-id')) + 1));
            });
        }
        setChecked(choice, active);

        const auto = items.filter(function (item) {
            return item.getAttribute('data-id') === '0';
        })[0];
        template.parentNode.insertBefore(choice, auto ? auto.nextSibling : items[0]);
    }

    // A browser's own HLS player finishes the segment it is loading before it asks for the one a seek
    // needs, and the server may be holding that segment back for its interpolated version. Told of the
    // seek at once, the server answers with what it has. Media events do not bubble, hence the capture.
    document.addEventListener('seeking', function (event) {
        const video = event.target;
        const source = (video && (video.currentSrc || video.src)) || '';
        const session = /[?&]PlaySessionId=([0-9a-f]+)/i.exec(source);
        if (!session || !/[?&]Framerate=60(&|$)/i.test(source) || !window.ApiClient) {
            return;
        }
        window.ApiClient.ajax({
            type: 'POST',
            url: window.ApiClient.getUrl('SmoothMotion/Seek', { playSessionId: session[1] })
        }).then(null, function () {
            // The seek goes on either way, only slower.
        });
    }, true);

    // The sheet is built in one go and then shown, so it is complete when it appears.
    new MutationObserver(function () {
        document.querySelectorAll('.actionSheet:not([' + DONE + '])').forEach(function (sheet) {
            sheet.setAttribute(DONE, '');
            whenEnabled(function () {
                addChoice(sheet);
            });
        });
    }).observe(document.body, { childList: true, subtree: true });
})();
