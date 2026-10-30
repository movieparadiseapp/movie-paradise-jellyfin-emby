define(['baseView', 'loading', 'emby-input', 'emby-button'], function (BaseView, loading) {
    'use strict';

    var pluginId = '8b3c2f4e-5d6a-4e7b-9c1d-2e3f4a5b6c7d';
    var stateText = {
        notLinked: 'Not linked', pending: 'Waiting for approval', linked: 'Linked', needsRelink: 'Needs to link again',
        unlinked: 'Unlinked', failed: 'Link failed'
    };

    function el(tag, text, attrs) {
        var e = document.createElement(tag);
        if (text !== undefined && text !== null) { e.textContent = text; }
        Object.keys(attrs || {}).forEach(function (k) { e.setAttribute(k, attrs[k]); });
        return e;
    }
    function api(method, path) {
        return ApiClient.ajax({ type: method, url: ApiClient.getUrl('MovieParadise/' + path), dataType: method === 'GET' ? 'json' : undefined });
    }

    function View(view, params) {
        BaseView.apply(this, arguments);
        var self = this;
        this.timer = null;
        view.querySelector('#mpSyncNow').addEventListener('click', function () { api('POST', 'SyncNow').then(function () { self.load(); }); });
        view.querySelector('#mpServerForm').addEventListener('submit', function (e) {
            e.preventDefault();
            loading.show();
            ApiClient.getPluginConfiguration(pluginId).then(function (c) {
                c.Label = view.querySelector('#mpLabel').value.trim();
                c.ApiBase = view.querySelector('#mpApiBase').value.trim();
                c.Resource = view.querySelector('#mpResource').value.trim();
                c.ClientIdOverride = view.querySelector('#mpClient').value.trim();
                return ApiClient.updatePluginConfiguration(pluginId, c);
            }).then(function () { loading.hide(); });
            return false;
        });
    }
    Object.assign(View.prototype, BaseView.prototype);

    View.prototype.load = function () {
        var self = this;
        return api('GET', 'Status').then(function (data) { self.render(data); }, function () {
            self.view.querySelector('#mpUsers').textContent = 'Movie Paradise is starting. Reload in a moment.';
        });
    };

    View.prototype.act = function (path) {
        var self = this;
        loading.show();
        return api('POST', 'Users/' + path).then(function () { return self.load(); }, function () {
            self.view.querySelector('#mpUsers').insertBefore(el('p', 'Movie Paradise could not do that now. Try again in a moment.'), self.view.querySelector('#mpUsers').firstChild);
        }).then(function () { loading.hide(); });
    };

    View.prototype.render = function (data) {
        var self = this, v = this.view;
        var root = v.querySelector('#mpUsers');
        if (data.StartupFailure) {
            // The plugin could not start (the server runs on without it): say why, nothing else is usable.
            v.querySelector('#mpNoClient').style.display = 'none';
            root.textContent = 'Movie Paradise could not start: ' + data.StartupFailure +
                ' The server runs on without it. Fix the cause, then restart the server.';
            return;
        }
        v.querySelector('#mpNoClient').style.display = data.ClientConfigured ? 'none' : 'block';
        root.textContent = '';
        var anyPending = false;
        data.Users.forEach(function (u) {
            var s = u.Status;
            var state = s.State.charAt(0).toLowerCase() + s.State.slice(1);
            var card = el('div', null, { style: 'padding:1em;margin-bottom:1em' });
            card.appendChild(el('h4', u.Name + ': ' + (stateText[state] || s.State) + (s.Username ? ' (' + s.Username + ')' : '')));
            if (state === 'pending') {
                anyPending = true;
                card.appendChild(el('p', 'Go to ' + s.VerificationUri + ' and enter this code: ' + s.UserCode));
            }
            if (s.Trakt !== 'Clear') {
                card.appendChild(el('p', s.Trakt === 'Blocked' ? 'Trakt is connected for this user here: sync is held.' : 'The Trakt plugin’s settings could not be read: sync is held.'));
            }
            var b;
            if (state === 'linked' || state === 'needsRelink') {
                b = el('button', 'Unlink', { is: 'emby-button', type: 'button', 'class': 'raised' });
                b.addEventListener('click', function () { self.act(u.Id + '/Unlink'); });
            } else if (data.ClientConfigured) {
                b = el('button', state === 'pending' ? 'New code' : 'Link', { is: 'emby-button', type: 'button', 'class': 'raised' });
                b.addEventListener('click', function () { self.act(u.Id + '/Link'); });
            }
            if (b) { card.appendChild(b); }
            var facts = [];
            if (s.LastPassAt) { facts.push('Last sync: ' + new Date(s.LastPassAt).toLocaleString()); }
            if (s.ReviewItems > 0) { facts.push(s.ReviewItems + ' items need a look'); }
            if (s.ToWatch === 'review') { facts.push('the To Watch playlist needs the person to reset it'); }
            if (facts.length) { card.appendChild(el('p', facts.join('. ') + '.', { 'class': 'fieldDescription' })); }
            root.appendChild(card);
        });
        if (this.timer) { clearTimeout(this.timer); this.timer = null; }
        if (anyPending) { this.timer = setTimeout(function () { self.load(); }, 5000); }
    };

    View.prototype.onResume = function (options) {
        BaseView.prototype.onResume.apply(this, arguments);
        var v = this.view;
        ApiClient.getPluginConfiguration(pluginId).then(function (c) {
            v.querySelector('#mpLabel').value = c.Label || '';
            v.querySelector('#mpApiBase').value = c.ApiBase || '';
            v.querySelector('#mpResource').value = c.Resource || '';
            v.querySelector('#mpClient').value = c.ClientIdOverride || '';
        });
        this.load();
    };

    View.prototype.onPause = function () {
        BaseView.prototype.onPause.apply(this, arguments);
        if (this.timer) { clearTimeout(this.timer); this.timer = null; }
    };

    return View;
});
