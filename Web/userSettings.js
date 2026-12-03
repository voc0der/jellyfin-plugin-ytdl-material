// Offers "Show all libraries" on jellyfin-web's Home settings, in the ytdl-material library's own
// section. jellyfin-web loads this on every page; it does nothing until that page shows the
// library's section, and adds the choice only when the server says the signed-in user may make it.
(function () {
    'use strict';

    var MARK = 'ytdlMaterialShowAllLibraries';
    var HELP = 'See every ytdl-material account\'s videos and playlists, not only your own and those shared '
        + 'with everyone. Takes effect as soon as it is switched.';
    var asked = null;
    var queued = false;

    function client() {
        var apiClient = window.ApiClient;
        return apiClient && typeof apiClient.getUrl === 'function' && typeof apiClient.ajax === 'function' ? apiClient : null;
    }

    function plainId(id) {
        return String(id || '').replace(/-/g, '').toLowerCase();
    }

    // The page also opens for another user, from the dashboard; the choice is only ever the
    // signed-in user's own, so it is not offered there.
    function isOwnSettings(apiClient) {
        var query = (window.location.hash.split('?')[1] || '') + '&' + window.location.search.replace(/^\?/, '');
        var match = /(?:^|&)userId=([^&]+)/i.exec(query);
        return !match || plainId(decodeURIComponent(match[1])) === plainId(apiClient.getCurrentUserId());
    }

    function sectionOf(container, libraryId) {
        var fields = container.querySelectorAll('[data-folderid]');
        for (var i = 0; i < fields.length; i++) {
            if (plainId(fields[i].getAttribute('data-folderid')) === libraryId) {
                return fields[i].closest('.verticalSection');
            }
        }

        return null;
    }

    function save(input, note) {
        var apiClient = client();
        var wanted = input.checked;
        input.disabled = true;
        apiClient.ajax({
            type: 'POST',
            url: apiClient.getUrl('Plugins/YtdlMaterial/UserSettings'),
            data: JSON.stringify({ showAllLibraries: wanted }),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (settings) {
            input.checked = !!(settings && settings.showAllLibraries);
            note.textContent = HELP;
        }, function () {
            input.checked = !wanted;
            note.textContent = 'This could not be saved. ' + HELP;
        }).then(function () {
            input.disabled = false;
        });
    }

    function render(section, settings) {
        var field = document.createElement('div');
        field.className = 'checkboxContainer checkboxContainer-withDescription ' + MARK;
        field.innerHTML = '<label><input type="checkbox" is="emby-checkbox" /><span>Show all libraries</span></label>'
            + '<div class="fieldDescription checkboxFieldDescription"></div>';
        var input = field.querySelector('input');
        var note = field.querySelector('.fieldDescription');
        note.textContent = HELP;
        input.checked = !!settings.showAllLibraries;
        input.addEventListener('change', function () {
            save(input, note);
        });

        var checkboxes = section.querySelector('.checkboxListContainer');
        section.insertBefore(field, checkboxes ? checkboxes.nextSibling : null);
    }

    function scan() {
        var container = document.querySelector('#homeScreenPreferencesPage .perLibrarySettings');
        var rendered = container && container.firstElementChild;
        var apiClient = client();

        // jellyfin-web fills the sections afresh each time the page shows, so each filling is
        // asked about once.
        if (!rendered || rendered === asked || !apiClient || container.querySelector('.' + MARK)) {
            return;
        }

        asked = rendered;
        if (!isOwnSettings(apiClient)) {
            return;
        }

        apiClient.ajax({
            type: 'GET',
            url: apiClient.getUrl('Plugins/YtdlMaterial/UserSettings'),
            dataType: 'json'
        }).then(function (settings) {
            if (!settings || !settings.available || !settings.libraryId || container.querySelector('.' + MARK)) {
                return;
            }

            var section = sectionOf(container, plainId(settings.libraryId));
            if (section) {
                render(section, settings);
            }
        }, function () {
            // Not offered: the plugin is off, or the user is signed out.
        });
    }

    function schedule() {
        if (!queued) {
            queued = true;
            window.setTimeout(function () {
                queued = false;
                scan();
            }, 100);
        }
    }

    new MutationObserver(schedule).observe(document.documentElement, { childList: true, subtree: true });
    schedule();
}());
