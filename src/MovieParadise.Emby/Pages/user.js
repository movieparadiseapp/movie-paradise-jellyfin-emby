define(['baseView', 'loading', 'emby-button', 'emby-checkbox'], function (BaseView, loading) {
    'use strict';

    var stateText = {
        notLinked: 'Not linked', pending: 'Waiting for approval', linked: 'Linked', needsRelink: 'Needs to link again',
        unlinked: 'Unlinked', failed: 'Link failed'
    };
    var failureText = {
        webhook_connected: 'This account has an Emby webhook in Movie Paradise. Remove it there, then link again.',
        expired: 'The code expired before it was approved.', access_denied: 'The link was declined.',
        restarted: 'The server restarted while the code was shown. Start again.',
        account_unavailable: 'Movie Paradise could not be reached to finish the link. Start again.'
    };
    var switches = [
        ['SyncEnabled', 'Sync is on (off pauses both directions; nothing is lost)'],
        ['ServerToMp', 'Report what I watch here to Movie Paradise (off: only receive)'],
        ['MpToServer', 'Apply Movie Paradise to this server'],
        ['ToWatch', 'Keep my To Watch list as a private playlist here'],
        ['UnwatchToMp', 'Also remove watches in Movie Paradise when I mark something unwatched here']
    ];

    function el(tag, text, attrs) {
        var e = document.createElement(tag);
        if (text !== undefined && text !== null) { e.textContent = text; }
        Object.keys(attrs || {}).forEach(function (k) { e.setAttribute(k, attrs[k]); });
        return e;
    }
    function api(method, path, body) {
        var req = { type: method, url: ApiClient.getUrl('MovieParadise/' + path), dataType: 'json' };
        if (body !== undefined) { req.data = JSON.stringify(body); req.contentType = 'application/json'; }
        return ApiClient.ajax(req);
    }

    function View(view, params) {
        BaseView.apply(this, arguments);
        this.timer = null;
    }
    Object.assign(View.prototype, BaseView.prototype);

    View.prototype.load = function () {
        var self = this;
        return api('GET', 'Me/Status').then(function (s) { self.render(s); }, function () {
            self.view.querySelector('#mpState').textContent = 'Movie Paradise is starting. Reload in a moment.';
        });
    };

    View.prototype.act = function (method, path, body) {
        var self = this;
        loading.show();
        return api(method, 'Me/' + path, body).then(function (s) { if (s && s.State) { self.render(s); } else { return self.load(); } },
            function () { self.view.querySelector('#mpFacts').textContent = 'Movie Paradise could not do that now. Try again in a moment.'; })
            .then(function () { loading.hide(); });
    };

    View.prototype.render = function (s) {
        var self = this, v = this.view;
        if (s.StartupFailure) {
            // The plugin could not start (the server runs on without it): say why, nothing else is usable.
            v.querySelector('#mpState').textContent = 'Movie Paradise could not start: ' + s.StartupFailure +
                ' The server runs on without it. Ask the server\'s administrator.';
            return;
        }
        var state = s.State.charAt(0).toLowerCase() + s.State.slice(1);
        var head = v.querySelector('#mpState');
        head.textContent = '';
        head.appendChild(el('h3', (stateText[state] || s.State) + (s.Username ? ' (' + s.Username + ')' : '')));
        if (state === 'pending') {
            head.appendChild(el('p', 'Go to ' + s.VerificationUri + ' and enter this code:'));
            head.appendChild(el('p', s.UserCode, { style: 'font-size:2em;font-weight:bold;letter-spacing:0.1em' }));
        }
        if (state === 'failed' && s.Failure) {
            head.appendChild(el('p', failureText[s.Failure] || ('The link did not finish (' + s.Failure + ').')));
        }
        if (s.Trakt !== 'Clear') {
            head.appendChild(el('p', s.Trakt === 'Blocked'
                ? 'Trakt is connected for you on this server. Unlink Trakt here to sync with Movie Paradise.'
                : 'The Trakt plugin’s settings could not be read, so sync is held for you.'));
        }
        var actions = v.querySelector('#mpActions');
        actions.textContent = '';
        function button(text, onClick) {
            var b = el('button', text, { is: 'emby-button', type: 'button', 'class': 'raised' });
            b.addEventListener('click', onClick);
            actions.appendChild(b);
        }
        if (state === 'linked' || state === 'needsRelink') {
            if (state === 'needsRelink') { button('Link again', function () { self.act('POST', 'Link'); }); }
            button('Unlink', function () { self.act('POST', 'Unlink'); });
        } else {
            button(state === 'pending' ? 'New code' : 'Link my account', function () { self.act('POST', 'Link'); });
        }
        if (s.ToWatch === 'review') {
            actions.appendChild(el('p', 'Your To Watch playlist could not be confirmed after an interruption. Delete any playlist named "Movie Paradise To Watch" that you did not make, then reset it.'));
            button('Reset my To Watch playlist', function () { self.act('POST', 'ToWatch/Reset'); });
        }
        var form = v.querySelector('#mpSwitches');
        form.textContent = '';
        if (state === 'linked' || state === 'needsRelink' || state === 'unlinked') {
            switches.forEach(function (sw) {
                var label = el('label', null, { 'class': 'checkboxContainer' });
                var box = el('input', null, { type: 'checkbox', is: 'emby-checkbox' });
                box.checked = !!s.Settings[sw[0]];
                box.addEventListener('change', function () {
                    var next = Object.assign({}, s.Settings);
                    next[sw[0]] = box.checked;
                    self.act('PUT', 'Settings', next);
                });
                label.appendChild(box);
                label.appendChild(el('span', sw[1]));
                form.appendChild(label);
            });
        }
        var base = v.querySelector('#mpBaseline');
        base.textContent = '';
        if (state === 'linked' && s.BaselineCount > 0) {
            base.appendChild(el('p', s.BaselineCount + ' items were already played here when you linked. They are not sent unless you bring them in. '
                + 'If these came from Trakt or another service, Movie Paradise may already have them, and watches you removed in Movie Paradise could come back. '
                + 'Emby may also show an item as played because it shares a record with one you watched; it would be sent too.'));
            var b = el('button', 'Bring my earlier watches from this server', { is: 'emby-button', type: 'button', 'class': 'raised' });
            b.addEventListener('click', function () { self.act('POST', 'BringEarlierWatches'); });
            base.appendChild(b);
        }
        var facts = [];
        if (s.LastPassAt) { facts.push('Last sync: ' + new Date(s.LastPassAt).toLocaleString() + (s.LastPassOutcome && s.LastPassOutcome !== 'ok' ? ' (' + s.LastPassOutcome + ')' : '')); }
        if (s.ReviewItems > 0) { facts.push(s.ReviewItems + ' items need a look in Movie Paradise'); }
        if (s.PendingReleases > 0) { facts.push(s.PendingReleases + ' old connections are still being closed'); }
        v.querySelector('#mpFacts').textContent = facts.length ? facts.join('. ') + '.' : '';
        if (this.timer) { clearTimeout(this.timer); this.timer = null; }
        if (state === 'pending') { this.timer = setTimeout(function () { self.load(); }, 5000); }
    };

    View.prototype.onResume = function (options) {
        BaseView.prototype.onResume.apply(this, arguments);
        this.load();
    };

    View.prototype.onPause = function () {
        BaseView.prototype.onPause.apply(this, arguments);
        if (this.timer) { clearTimeout(this.timer); this.timer = null; }
    };

    return View;
});
