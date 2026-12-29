'use strict';

// Güvenlik politikası ekranı: BitLocker kuralları, istisnalar ve değişikliğin
// etkisini kaydetmeden gösteren önizleme. Ortak yardımcılar app.js içindedir.

const expectationLabels = {
    running: { all: 'Tümü çalışmalı', any: 'En az biri çalışmalı' },
    installed: { all: 'Tümü kurulu olmalı', any: 'En az biri kurulu olmalı' },
    notRunning: { all: 'Hiçbiri çalışmamalı', any: 'Hiçbiri çalışmamalı' },
    notInstalled: { all: 'Hiçbiri kurulu olmamalı', any: 'Hiçbiri kurulu olmamalı' }
};

const levelLabels = {
    ok: 'Uygun',
    warning: 'Uyarı',
    risk: 'Riskli',
    ignored: 'Kapsam dışı'
};

const levelClasses = {
    ok: 'text-ok',
    warning: 'text-warn',
    risk: 'text-bad',
    ignored: 'muted'
};

const exceptionScopes = {
    machineName: {
        label: 'Makine adı',
        placeholder: 'IST-LAB-*',
        help: '* herhangi bir metin, ? tek karakter yerine geçer. Büyük/küçük harf fark etmez.'
    },
    domain: {
        label: 'Domain / çalışma grubu',
        placeholder: 'ORNEK veya *.local',
        help: 'Makine listesinde görünen domain veya çalışma grubu. * ve ? kullanılabilir.'
    },
    model: {
        label: 'Bilgisayar modeli',
        placeholder: '*Virtual*',
        help: 'Makine listesinde görünen model. * ve ? kullanılabilir.'
    }
};

const bitLockerSeverityFields = [
    ['unencryptedSeverity', 'Disk şifrelenmemiş'],
    ['weakMethodSeverity', 'Kabul edilmeyen yöntemle şifreli'],
    ['suspendedSeverity', 'Koruma askıda veya kapalı'],
    ['incompleteSeverity', 'Şifreleme tamamlanmamış'],
    ['unreadableSeverity', 'BitLocker bilgisi okunamıyor']
];

function levelClass(level) {
    return levelClasses[level] || 'text-bad';
}

function levelLabel(level) {
    return levelLabels[level] || 'Riskli';
}

function expectationLabel(product) {
    const labels = expectationLabels[product.expectation] || expectationLabels.running;
    return labels[product.matchMode === 'any' ? 'any' : 'all'];
}

function severityOptions(selected, includeIgnore) {
    const options = [
        ['risk', 'Riskli say'],
        ['warning', 'Yalnızca uyarı ver']
    ];
    if (includeIgnore) {
        options.push(['ignore', 'Yok say']);
    }

    return options.map(([value, label]) =>
        `<option value="${value}"${value === selected ? ' selected' : ''}>${label}</option>`).join('');
}

// ---------- Ekran ----------

async function loadPolicy() {
    try {
        // Ürün adları istisna tablosunda ve formunda gösterilir.
        const [policy, products] = await Promise.all([
            api('/api/admin/policy'),
            api('/api/admin/products')
        ]);
        state.products = products;
        applyPolicy(policy);
        renderBitLockerPolicy(policy);
    } catch (error) {
        if (error.status !== 401) {
            toast(`Güvenlik politikası alınamadı: ${describeError(error)}`, 'error');
            byId('exception-table-body').innerHTML =
                '<tr><td colspan="7" class="empty-state">Güvenlik politikası yüklenemedi.</td></tr>';
        }
    }
}

function applyPolicy(policy) {
    state.policy = policy;
    updateConfigVersionUi(policy.configVersion);
    if (state.session) {
        state.session.configVersion = policy.configVersion;
    }

    renderExceptionTable();
}

function renderBitLockerPolicy(policy) {
    const rules = policy.bitLocker;
    byId('policy-bitlocker-enabled').checked = rules.enabled;
    byId('policy-system-drive-only').checked = rules.systemDriveOnly;
    byId('policy-exempt-models').value = (rules.exemptModels || []).join('\n');

    byId('policy-methods').innerHTML = (policy.knownBitLockerMethods || []).map(method => `
        <label class="check">
            <input type="checkbox" name="policy-method" value="${escapeHtml(method)}"${rules.acceptedMethods.includes(method) ? ' checked' : ''}>
            <span>${escapeHtml(method)}</span>
        </label>`).join('');

    byId('policy-severities').innerHTML = bitLockerSeverityFields.map(([key, label]) => `
        <label class="severity-row">
            <span>${label}</span>
            <select data-severity="${key}">${severityOptions(rules[key], true)}</select>
        </label>`).join('');

    byId('policy-form-error').classList.add('hidden');
    byId('policy-preview').classList.add('hidden');
    updateBitLockerFormState();
}

function updateBitLockerFormState() {
    // Kontrol kapalıyken alt ayarlar etkisizdir; değerleri korunur.
    byId('policy-bitlocker-rules').disabled = !byId('policy-bitlocker-enabled').checked;
}

function collectBitLockerPolicy() {
    const draft = {
        enabled: byId('policy-bitlocker-enabled').checked,
        systemDriveOnly: byId('policy-system-drive-only').checked,
        acceptedMethods: Array.from(document.querySelectorAll('input[name="policy-method"]:checked'))
            .map(input => input.value),
        exemptModels: byId('policy-exempt-models').value
            .split(/[\n,;]+/)
            .map(model => model.trim())
            .filter(Boolean)
    };

    document.querySelectorAll('#policy-severities [data-severity]').forEach(select => {
        draft[select.dataset.severity] = select.value;
    });
    return draft;
}

async function saveBitLockerPolicy(event) {
    event.preventDefault();

    const button = byId('policy-save');
    const errorElement = byId('policy-form-error');
    errorElement.classList.add('hidden');
    setButtonBusy(button, true, 'Kaydediliyor...');

    try {
        const previousVersion = state.policy?.configVersion;
        const policy = await api('/api/admin/policy/bitlocker', { method: 'PUT', body: collectBitLockerPolicy() });
        applyPolicy(policy);
        renderBitLockerPolicy(policy);
        toast(
            policy.configVersion === previousVersion
                ? 'Kurallarda değişiklik yok.'
                : 'BitLocker kuralları kaydedildi. Bütün makineler yeniden değerlendirildi; ajanlar en geç 45 saniye içinde güncellenir.',
            'success');
    } catch (error) {
        if (!error.handled) {
            showInlineError(errorElement, describeError(error));
        }
    } finally {
        setButtonBusy(button, false);
    }
}

function showInlineError(element, message) {
    element.textContent = message;
    element.classList.remove('hidden');
    element.scrollIntoView({ block: 'nearest' });
}

// ---------- Önizleme ----------

async function previewPolicy(body, button, container, errorElement) {
    errorElement?.classList.add('hidden');
    setButtonBusy(button, true, 'Hesaplanıyor...');

    try {
        const preview = await api('/api/admin/policy/preview', { method: 'POST', body });
        container.innerHTML = previewMarkup(preview);
        container.classList.remove('hidden');
        container.scrollIntoView({ block: 'nearest' });
    } catch (error) {
        container.classList.add('hidden');
        if (!error.handled) {
            if (errorElement) {
                showInlineError(errorElement, describeError(error));
            } else {
                toast(describeError(error), 'error');
            }
        }
    } finally {
        setButtonBusy(button, false);
    }
}

function previewMarkup(preview) {
    if (preview.total === 0) {
        return '<p>Henüz rapor gönderen makine olmadığı için etki hesaplanamıyor.</p>';
    }

    const lines = [
        `<p><strong>Kaydedilirse:</strong> riskli ${formatCount(preview.currentRisky)} → ${formatCount(preview.newRisky)}, ` +
        `uyarılı ${formatCount(preview.currentWarning)} → ${formatCount(preview.newWarning)} ` +
        `<span class="muted">(${formatCount(preview.total)} makinenin son raporuna göre)</span></p>`
    ];

    const names = (list, count) => {
        const rest = count - list.length;
        return escapeHtml(list.join(', ')) + (rest > 0 ? ` ve ${formatCount(rest)} makine daha` : '');
    };

    if (preview.becomesRiskyCount > 0) {
        lines.push(`<p><span class="text-bad">Riskli olacak (${formatCount(preview.becomesRiskyCount)}):</span> ${names(preview.becomesRisky, preview.becomesRiskyCount)}</p>`);
    }

    if (preview.becomesHealthyCount > 0) {
        lines.push(`<p><span class="text-ok">Sağlıklı olacak (${formatCount(preview.becomesHealthyCount)}):</span> ${names(preview.becomesHealthy, preview.becomesHealthyCount)}</p>`);
    }

    if (preview.affectedCount === 0) {
        lines.push('<p>Hiçbir makinenin sonucu değişmiyor.</p>');
    } else if (preview.becomesRiskyCount === 0 && preview.becomesHealthyCount === 0) {
        lines.push(`<p>Makinelerin genel durumu değişmiyor; ${formatCount(preview.affectedCount)} makinede risk nedeni veya uyarı değişiyor.</p>`);
    }

    return lines.join('');
}

// ---------- İstisnalar ----------

function targetLabel(target, products = state.products) {
    if (target === '*') {
        return 'Tüm kontroller';
    }

    if (target === 'bitlocker') {
        return 'BitLocker';
    }

    const id = String(target).replace(/^product:/, '');
    return products.find(product => product.id === id)?.displayName || id;
}

function exceptionScopeText(item) {
    if (item.scope === 'machine') {
        return { label: 'Tek makine', value: textOr(item.machineName, item.pattern) };
    }

    return { label: exceptionScopes[item.scope]?.label || item.scope, value: item.pattern };
}

function exceptionExpiryText(item) {
    return item.expiresUtc ? formatDate(item.expiresUtc) : 'Süresiz';
}

function renderExceptionTable() {
    const body = byId('exception-table-body');
    const exceptions = state.policy?.exceptions || [];
    if (exceptions.length === 0) {
        body.innerHTML = '<tr><td colspan="7" class="empty-state">Tanımlı istisna yok. Kurallar bütün makinelere aynı şekilde uygulanıyor.</td></tr>';
        return;
    }

    body.innerHTML = exceptions.map(item => {
        const scope = exceptionScopeText(item);
        return `
            <tr>
                <td>
                    <div class="machine-name">${escapeHtml(scope.value)}</div>
                    <div class="cell-sub">${escapeHtml(scope.label)}</div>
                </td>
                <td><div class="chip-list">${item.targets.map(target => `<span class="chip chip-neutral">${escapeHtml(targetLabel(target))}</span>`).join('')}</div></td>
                <td>${item.effect === 'warning' ? 'Yalnızca uyarı' : 'Yok say'}</td>
                <td class="reason-cell">
                    <div>${escapeHtml(item.reason)}</div>
                    <div class="cell-sub">${escapeHtml(textOr(item.updatedBy, '-'))} · ${escapeHtml(formatDate(item.updatedAtUtc))}</div>
                </td>
                <td>${item.expired
                    ? `<span class="badge badge-neutral">Süresi doldu</span><div class="cell-sub">${escapeHtml(exceptionExpiryText(item))}</div>`
                    : escapeHtml(exceptionExpiryText(item))}</td>
                <td>${formatCount(item.matchingMachineCount)}</td>
                <td class="align-right">
                    <button class="btn btn-ghost btn-sm" type="button" data-exception-action="edit" data-exception-id="${escapeHtml(item.id)}">Düzenle</button>
                    <button class="btn btn-ghost btn-sm text-bad" type="button" data-exception-action="delete" data-exception-id="${escapeHtml(item.id)}">Sil</button>
                </td>
            </tr>`;
    }).join('');
}

/** Makine ayrıntısından açılır; form o makine için doldurulmuş gelir. */
async function openExceptionForMachine(summary) {
    try {
        const [policy, products] = await Promise.all([
            api('/api/admin/policy'),
            api('/api/admin/products')
        ]);
        state.policy = policy;
        state.products = products;
        openExceptionForm(null, summary);
    } catch (error) {
        if (!error.handled) {
            toast(`İstisna formu açılamadı: ${describeError(error)}`, 'error');
        }
    }
}

/**
 * @param item    Düzenlenen istisna; yeni istisna için null.
 * @param machine Makine ayrıntısından açıldıysa makine özeti.
 */
function openExceptionForm(item, machine) {
    const editing = Boolean(item);
    const fixedMachine = machine
        ? { id: machine.machineId, name: textOr(machine.machineName, machine.machineId) }
        : item?.scope === 'machine'
            ? { id: item.pattern, name: textOr(item.machineName, item.pattern) }
            : null;
    const initialScope = item?.scope || (fixedMachine ? 'machine' : 'machineName');
    const targets = item?.targets ||
        (machine?.productStatuses || [])
            .filter(status => status.level === 'risk' || status.level === 'warning')
            .map(status => `product:${status.productId}`);
    const hasBitLockerIssue = !item && [...(machine?.riskReasons || []), ...(machine?.warnings || [])]
        .some(reason => /bitlocker/i.test(reason));
    const isSelected = target => targets.includes(target) || (target === 'bitlocker' && hasBitLockerIssue);
    const expiresOn = item?.expiresUtc ? toDateInputValue(new Date(item.expiresUtc)) : '';

    const scopeOptions = [
        ...(fixedMachine ? [['machine', `Yalnızca ${fixedMachine.name}`]] : []),
        ...Object.entries(exceptionScopes).map(([value, scope]) => [value, `${scope.label} deseni`])
    ];
    const checkbox = (value, label, note = '') => `
        <label class="check">
            <input type="checkbox" name="exception-target" value="${escapeHtml(value)}"${isSelected(value) ? ' checked' : ''}>
            <span>${escapeHtml(label)}${note ? ` <span class="muted">${escapeHtml(note)}</span>` : ''}</span>
        </label>`;

    const markup = `
        <div class="modal-head">
            <div>
                <p class="eyebrow">${editing ? 'İstisnayı Düzenle' : 'Yeni İstisna'}</p>
                <h2>${fixedMachine ? escapeHtml(fixedMachine.name) : editing ? escapeHtml(item.pattern) : 'İstisna ekle'}</h2>
            </div>
            <button class="modal-close" type="button" data-close-modal aria-label="Kapat">×</button>
        </div>
        <div class="modal-body">
            <form id="exception-form" class="stack" novalidate>
                <div class="field-row">
                    <label class="field">
                        <span>Kapsam</span>
                        <select id="exception-scope">${scopeOptions.map(([value, label]) =>
                            `<option value="${value}"${value === initialScope ? ' selected' : ''}>${escapeHtml(label)}</option>`).join('')}</select>
                    </label>
                    <label class="field" id="exception-pattern-field">
                        <span>Desen</span>
                        <input id="exception-pattern" maxlength="256" autocomplete="off" spellcheck="false" value="${item && item.scope !== 'machine' ? escapeHtml(item.pattern) : ''}">
                        <small id="exception-pattern-help"></small>
                    </label>
                </div>
                <fieldset class="check-group">
                    <legend>Uygulanacak kontroller</legend>
                    ${checkbox('*', 'Tüm kontroller')}
                    ${checkbox('bitlocker', 'BitLocker')}
                    ${state.products.map(product => checkbox(`product:${product.id}`, product.displayName, product.enabled ? '' : '(pasif)')).join('')}
                </fieldset>
                <div class="field-row">
                    <label class="field">
                        <span>Etki</span>
                        <select id="exception-effect">
                            <option value="ignore"${item?.effect !== 'warning' ? ' selected' : ''}>Yok say</option>
                            <option value="warning"${item?.effect === 'warning' ? ' selected' : ''}>Yalnızca uyarı ver</option>
                        </select>
                        <small>"Yok say" kontrolü bu makinelerde kapatır. "Yalnızca uyarı ver" sorunu gösterir ama makineyi riskli yapmaz.</small>
                    </label>
                    <label class="field">
                        <span>Son geçerlilik günü (isteğe bağlı)</span>
                        <input id="exception-expires" type="date" value="${expiresOn}" min="${toDateInputValue(new Date())}">
                        <small>Seçilen günün sonunda istisna kendiliğinden kalkar. Boş bırakılırsa süresizdir.</small>
                    </label>
                </div>
                <label class="field">
                    <span>Gerekçe</span>
                    <input id="exception-reason" maxlength="300" value="${escapeHtml(item?.reason || '')}" placeholder="Ör. laboratuvar cihazı, TPM yok" autocomplete="off">
                </label>
                <div id="exception-preview" class="preview-box hidden" role="status"></div>
                <p id="exception-form-error" class="form-error hidden" role="alert"></p>
                <div class="modal-footer">
                    <button id="exception-preview-button" class="btn btn-secondary btn-push" type="button">Etkiyi önizle</button>
                    <button class="btn btn-secondary" type="button" data-close-modal>Vazgeç</button>
                    <button id="exception-save" class="btn btn-primary" type="submit">${editing ? 'Değişiklikleri kaydet' : 'İstisnayı ekle'}</button>
                </div>
            </form>
        </div>`;

    openModal(markup, false, { initialFocus: '#exception-scope' });

    const scopeSelect = byId('exception-scope');
    const patternInput = byId('exception-pattern');
    const machineValues = {
        machineName: machine?.machineName,
        domain: machine?.domainOrWorkgroup,
        model: machine?.computerModel
    };
    const updateScope = changed => {
        const scope = exceptionScopes[scopeSelect.value];
        byId('exception-pattern-field').classList.toggle('hidden', !scope);
        if (!scope) {
            return;
        }

        patternInput.placeholder = scope.placeholder;
        byId('exception-pattern-help').textContent = scope.help;
        if (changed) {
            patternInput.value = machineValues[scopeSelect.value] || '';
        }
    };
    const updateTargets = () => {
        // "Tüm kontroller" diğerlerini kapsar; ayrıca seçilmeleri anlamsızdır.
        const inputs = Array.from(document.querySelectorAll('input[name="exception-target"]'));
        const all = inputs.find(input => input.value === '*').checked;
        inputs.filter(input => input.value !== '*').forEach(input => {
            input.disabled = all;
        });
    };
    const collect = () => ({
        scope: scopeSelect.value,
        pattern: scopeSelect.value === 'machine' ? fixedMachine.id : patternInput.value.trim(),
        targets: Array.from(document.querySelectorAll('input[name="exception-target"]:checked:not(:disabled)'))
            .map(input => input.value),
        effect: byId('exception-effect').value,
        reason: byId('exception-reason').value.trim(),
        // Gün değişmediyse kayıtlı bitiş anı aynen gönderilir.
        expiresUtc: byId('exception-expires').value === expiresOn
            ? item?.expiresUtc || null
            : endOfDayUtc(byId('exception-expires').value)
    });

    updateScope(false);
    updateTargets();
    scopeSelect.addEventListener('change', () => updateScope(true));
    byId('exception-form').addEventListener('change', updateTargets);
    byId('exception-form').addEventListener('submit', event => saveException(event, item?.id, collect()));
    byId('exception-preview-button').addEventListener('click', event => {
        const draft = collect();
        // Gerekçe etkiyi değiştirmez; önizleme için zorunlu tutulmaz.
        draft.reason = draft.reason || 'önizleme';
        previewPolicy(
            { exceptionId: item?.id || null, exception: draft },
            event.currentTarget,
            byId('exception-preview'),
            byId('exception-form-error'));
    });

    const initialSnapshot = JSON.stringify(collect());
    setModalDirtyCheck(() => byId('exception-form') !== null && JSON.stringify(collect()) !== initialSnapshot);
}

function toDateInputValue(date) {
    if (Number.isNaN(date.getTime())) {
        return '';
    }

    const pad = value => String(value).padStart(2, '0');
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

function endOfDayUtc(value) {
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
    return match
        ? new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]), 23, 59, 59).toISOString()
        : null;
}

async function saveException(event, exceptionId, draft) {
    event.preventDefault();

    const errorElement = byId('exception-form-error');
    errorElement.classList.add('hidden');
    const button = byId('exception-save');
    setButtonBusy(button, true, 'Kaydediliyor...');

    try {
        const policy = await api(
            exceptionId
                ? `/api/admin/policy/exceptions/${encodeURIComponent(exceptionId)}`
                : '/api/admin/policy/exceptions',
            { method: exceptionId ? 'PUT' : 'POST', body: draft });
        applyPolicy(policy);
        closeModal();
        toast('İstisna kaydedildi. Etkilenen makineler yeniden değerlendirildi.', 'success');
        if (state.currentView === 'dashboard') {
            await loadDashboard({ silent: true });
        }
    } catch (error) {
        if (!error.handled && byId('exception-form-error')) {
            showInlineError(errorElement, describeError(error));
        }
    } finally {
        setButtonBusy(button, false);
    }
}

async function deleteException(exceptionId) {
    const item = (state.policy?.exceptions || []).find(exception => exception.id === exceptionId);
    if (!item || !window.confirm(
        `"${exceptionScopeText(item).value}" istisnası silinsin mi?\n\n` +
        'Eşleşen makineler genel kurallara göre yeniden değerlendirilir.')) {
        return;
    }

    try {
        applyPolicy(await api(`/api/admin/policy/exceptions/${encodeURIComponent(exceptionId)}`, { method: 'DELETE' }));
        toast('İstisna silindi.', 'success');
    } catch (error) {
        if (!error.handled) {
            toast(`İstisna silinemedi: ${describeError(error)}`, 'error');
        }
    }
}

// ---------- Makine ayrıntısındaki bölümler ----------

function machinePolicyMarkup(detail) {
    const warnings = detail.summary.warnings || [];
    const exceptions = detail.exceptions || [];
    // Ürün listesi bu ekranda yüklü olmayabilir; adlar makinenin kendi sonucundan alınır.
    const products = (detail.summary.productStatuses || [])
        .map(status => ({ id: status.productId, displayName: status.displayName }));
    return (warnings.length === 0
        ? ''
        : `<ul class="reason-list warn">${warnings.map(text => `<li>${escapeHtml(text)}</li>`).join('')}</ul>`) +
        (exceptions.length === 0
            ? ''
            : `<ul class="reason-list info">${exceptions.map(item => {
                const scope = exceptionScopeText(item);
                return `<li><strong>İstisna:</strong> ${escapeHtml(item.targets.map(target => targetLabel(target, products)).join(', '))} · ` +
                    `${item.effect === 'warning' ? 'yalnızca uyarı' : 'yok sayılıyor'} · ${escapeHtml(item.reason)} ` +
                    `<span class="muted">(${escapeHtml(scope.label)}: ${escapeHtml(scope.value)}, ${escapeHtml(item.expiresUtc ? `${formatDate(item.expiresUtc)} tarihine kadar` : 'süresiz')})</span></li>`;
            }).join('')}</ul>`);
}

function machineBitLockerMarkup(bitLocker) {
    const volumes = bitLocker?.volumes || [];
    const note = bitLocker?.applicable === false
        ? `<p class="muted small">Bu cihazda BitLocker değerlendirilmiyor. ${escapeHtml(bitLocker.note || '')}</p>`
        : '';
    if (volumes.length === 0) {
        return note || '<p class="muted small">BitLocker bilgisi okunamadı.</p>';
    }

    return `${note}<table class="compact-table">
        <thead><tr><th>Sürücü</th><th>Yöntem</th><th>Koruma</th><th>Durum</th></tr></thead>
        <tbody>${volumes.map(volume => `
            <tr>
                <td>${escapeHtml(volume.driveLetter)}</td>
                <td>${escapeHtml(volume.encryptionMethod)}</td>
                <td>${escapeHtml(bitLockerProtectionLabel(volume))}</td>
                <td class="${levelClass(volume.level)}">${levelLabel(volume.level)}</td>
            </tr>`).join('')}</tbody>
    </table>`;
}

function bindPolicyEvents() {
    byId('policy-form').addEventListener('submit', saveBitLockerPolicy);
    byId('policy-bitlocker-enabled').addEventListener('change', updateBitLockerFormState);
    byId('policy-form').addEventListener('change', () => byId('policy-preview').classList.add('hidden'));
    byId('policy-preview-button').addEventListener('click', event => previewPolicy(
        { bitLocker: collectBitLockerPolicy() },
        event.currentTarget,
        byId('policy-preview'),
        byId('policy-form-error')));
    byId('add-exception-button').addEventListener('click', () => openExceptionForm(null));

    byId('exception-table-body').addEventListener('click', event => {
        const button = event.target.closest('button[data-exception-action]');
        if (!button) {
            return;
        }

        if (button.dataset.exceptionAction === 'delete') {
            deleteException(button.dataset.exceptionId);
            return;
        }

        const item = (state.policy?.exceptions || []).find(exception => exception.id === button.dataset.exceptionId);
        if (item) {
            openExceptionForm(item);
        }
    });
}
