const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const fs = require('node:fs/promises');
const netPath = require('node:path');
const { pathToFileURL } = require('node:url');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

async function waitFor(action, timeout = 6500) {
    const until = Date.now() + timeout;
    do {
        const result = await action();
        if (result) return result;
        await delay(55);
    } while (Date.now() < until);
    throw new Error('Timed out waiting for condition');
}

async function verify() {
    const root = __dirname;
    const html = netPath.resolve(process.argv[2] || netPath.join(root, 'TETRA-Prototype.html'));
    const profile = await fs.mkdtemp(netPath.join(root, 'verify-profile-'));
    const chrome = spawn('C:/Program Files/Google/Chrome/Application/chrome.exe', [
        '--headless=new', '--disable-background-networking', '--no-first-run',
        '--no-default-browser-check', '--remote-debugging-port=0',
        '--user-data-dir=' + profile, '--window-size=1600,900', 'about:blank'
    ], { windowsHide: true, stdio: 'ignore' });
    let socket;
    try {
        const debugFile = netPath.join(profile, 'DevToolsActivePort');
        const address = await waitFor(async () => {
            try {
                const port = (await fs.readFile(debugFile, 'utf8')).split(/\r?\n/)[0];
                const targets = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
                return targets.find(t => t.type === 'page')?.webSocketDebuggerUrl;
            } catch { return null; }
        });
        let serial = 0;
        const responses = new Map();
        const errors = [];
        const network = [];
        socket = new WebSocket(address);
        await new Promise((resolve,reject) => {
            socket.addEventListener('open', resolve, { once:true });
            socket.addEventListener('error', reject, { once:true });
        });
        socket.addEventListener('message', ({ data }) => {
            const message = JSON.parse(data);
            if (message.id) {
                const reply = responses.get(message.id);
                responses.delete(message.id);
                if (reply) {
                    if (message.error) reply.reject(new Error(message.error.message));
                    else reply.resolve(message.result);
                }
            } else if (message.method === 'Runtime.exceptionThrown') {
                errors.push(message.params.exceptionDetails.exception?.description || message.params.exceptionDetails.text);
            } else if (message.method === 'Network.requestWillBeSent') {
                network.push(message.params.request.url.slice(0,200));
            }
        });
        const cdp = (method, params = {}) => new Promise((resolve,reject) => {
            const id = ++serial;
            responses.set(id, { resolve, reject });
            socket.send(JSON.stringify({ id, method, params }));
        });
        const js = async expression => {
            const r = await cdp('Runtime.evaluate', { expression, returnByValue:true, awaitPromise:true });
            if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
            return r.result.value;
        };
        const click = id => js('document.getElementById(' + JSON.stringify(id) + ').click()');
        const shot = async name => {
            const png = await cdp('Page.captureScreenshot', { format:'png', captureBeyondViewport:false });
            await fs.writeFile(netPath.join(root, name + '.png'), Buffer.from(png.data, 'base64'));
        };
        const move = (type,x,y,button='none',buttons=0) => cdp('Input.dispatchMouseEvent', { type,x,y,button,buttons,clickCount:1 });
        async function canvasPoint() {
            const start = await js("[[690,440], [720,420], [808,490], [750,532]].find(([x,y]) => document.elementFromPoint(x,y)?.id === 'orbit')");
            assert.ok(start, 'pointer starts on clear canvas rather than a member label');
            return start;
        }
        async function drag(endX = 805, endY = 469) {
            const [x, y] = await canvasPoint();
            const targetX = x + endX - 690, targetY = y + endY - 440;
            await move('mousePressed',x,y,'left',1);
            if (Math.hypot(targetX - x, targetY - y) > 150) {
                await move('mouseMoved',(x + targetX) / 2,(y + targetY) / 2,'none',1);
                await delay(45);
            }
            await move('mouseMoved',targetX,targetY,'none',1);
            await move('mouseReleased',targetX,targetY,'left',0);
            await delay(150);
        }
        const labels = () => js("Array.from(document.querySelectorAll('.node')).map(n => n.style.transform)");
        const radii = [.264, .241, .230, .233];
        async function cameraScale() {
            const diameters = await js('window.orbitTestDiameters');
            assert.equal(diameters.filter(value => value > 0).length, 4, 'all planet sprites measured');
            // The four centered vertices have zero total depth. The harmonic
            // mean of diameter-to-world-radius ratios cancels perspective.
            return 4 / diameters.reduce((total, diameter, index) => total + radii[index] / diameter, 0);
        }
        function assertScale(before, after, action) {
            assert.ok(Math.abs(after - before) < before * .002,
                `${action} changed camera scale from ${before.toFixed(2)} to ${after.toFixed(2)}`);
        }
        async function heightAboveRing() {
            // Reconstruct camera-space centers from their projected diameters,
            // then measure along the ring's normal in the default camera.
            const { centers, diameters, width, height } = await js(`(() => {
                const canvas = document.getElementById('orbit');
                return { centers:window.orbitTestCenters, diameters:window.orbitTestDiameters,
                    width:canvas.clientWidth, height:canvas.clientHeight };
            })()`);
            const focal = 4 / diameters.reduce((total, d, i) => total + radii[i] / d, 0);
            const yaw = .18, pitch = .12, roll = -.1, tilt = .23, inclination = .94;
            const u = -Math.sin(tilt) * Math.cos(inclination);
            const v = Math.cos(tilt) * Math.cos(inclination);
            const w = -Math.sin(inclination);
            const x = u * Math.cos(yaw) + w * Math.sin(yaw);
            const yawDepth = -u * Math.sin(yaw) + w * Math.cos(yaw);
            const y = v * Math.cos(pitch) - yawDepth * Math.sin(pitch);
            const z = v * Math.sin(pitch) + yawDepth * Math.cos(pitch);
            const nx = x * Math.cos(roll) - y * Math.sin(roll), ny = x * Math.sin(roll) + y * Math.cos(roll);
            return centers.map(([px, py], i) => {
                const ratio = diameters[i] / radii[i];
                const perspective = ratio / 2.024;
                return nx * (px - width / 2) / perspective + ny * (height * .44 - py) / perspective +
                    z * 5 * (focal / ratio - 1);
            });
        }
        async function reloadView() {
            await js('window.orbitTestPreviousPage = true');
            await cdp('Page.reload');
            await waitFor(() => js("!window.orbitTestPreviousPage && document.readyState === 'complete' && document.querySelector('.node')?.style.transform"));
        }
        await cdp('Runtime.enable');
        await cdp('Page.enable');
        await cdp('Network.enable');
        await cdp('Page.addScriptToEvaluateOnNewDocument', { source: `
            const planets = new WeakMap();
            let factory;
            window.orbitTestDiameters = [];
            const centers = window.orbitTestCenters = [];
            for (const type of ['pointerdown','pointermove','pointerup','pointercancel']) {
                document.addEventListener(type, event => {
                    window.orbitTestPointerTrace?.push([type, event.clientX, event.clientY, event.target.id, event.buttons]);
                }, true);
            }
            const clearRect = CanvasRenderingContext2D.prototype.clearRect;
            CanvasRenderingContext2D.prototype.clearRect = function(...args) {
                if (this.canvas.id === 'orbit' && window.orbitTestFrames && centers.length === 4) {
                    const labels = [...document.querySelectorAll('.node')];
                    const offsets = centers.map(([x, y], index) => {
                        if (labels[index].hidden) return null;
                        const tag = new DOMMatrixReadOnly(labels[index].style.transform);
                        return [tag.m41 - x, tag.m42 - y];
                    });
                    const radii = [.264, .241, .230, .233];
                    const scale = 4 / window.orbitTestDiameters.reduce((total, diameter, index) => total + radii[index] / diameter, 0);
                    window.orbitTestFrames.push({ time: performance.now(), offsets, scale });
                }
                return clearRect.apply(this, args);
            };
            Object.defineProperty(window, 'createTetraPlanetMaterial', {
                get: () => factory,
                set: create => {
                    factory = (index, color) => {
                        const sample = create(index, color);
                        return time => {
                            const texture = sample(time);
                            planets.set(texture, index);
                            return texture;
                        };
                    };
                }
            });
            const drawImage = CanvasRenderingContext2D.prototype.drawImage;
            CanvasRenderingContext2D.prototype.drawImage = function(image, ...args) {
                if (this.canvas.id === 'orbit' && planets.has(image)) {
                    const index = planets.get(image);
                    window.orbitTestDiameters[index] = args[2];
                    centers[index] = [args[0] + args[2] / 2, args[1] + args[3] / 2];
                }
                return drawImage.call(this, image, ...args);
            };
        ` });
        await cdp('Emulation.setDeviceMetricsOverride', { width:1600,height:900,deviceScaleFactor:1,mobile:false });
        await cdp('Page.navigate', { url:pathToFileURL(html).href });
        await waitFor(() => js("document.readyState === 'complete' && document.querySelectorAll('.node').length === 4 && document.querySelector('.node').style.transform"));
        assert.equal(await js('document.title'), 'TETRA');
        assert.equal(await js("document.querySelector('.view-controls') === null"), true);
        const before = await labels();
        const autoScale = await cameraScale();
        const initialHeight = await heightAboveRing();
        await waitFor(async () => JSON.stringify(await labels()) !== JSON.stringify(before), 2200);
        const [heldX, heldY] = await canvasPoint();
        await move('mousePressed',heldX,heldY,'left',1);
        const held = await labels();
        await waitFor(async () => JSON.stringify(await labels()) !== JSON.stringify(held), 2200);
        assertScale(autoScale, await cameraScale(), 'orbit while pointer is held');
        await move('mouseReleased',heldX,heldY,'left',0);
        console.log('PASS orbit runs without viewport zoom even while holding the pointer');

        await js('window.orbitTestFrames = []');
        await delay(1120);
        const laterHeight = await heightAboveRing();
        assert.ok(laterHeight.every((value, i) => Math.abs(value - initialHeight[i]) < .001),
            'the planets retain their heights above the ring plane while revolving');
        console.log('PASS revolving about the common center preserves the ring plane');
        const idleFrames = await js('window.orbitTestFrames.splice(0)');
        const idleFps = (idleFrames.length - 1) * 1000 / (idleFrames.at(-1).time - idleFrames[0].time);
        const [sweepX, sweepY] = await canvasPoint();
        await move('mousePressed',sweepX,sweepY,'left',1);
        for (let step = 1; step <= 80; step++) {
            await move('mouseMoved',sweepX + step * 2.5,sweepY + Math.sin(step * .085) * 52,'none',1);
            await delay(16);
        }
        await move('mouseReleased',sweepX + 200,sweepY,'left',0);
        const frames = await js('window.orbitTestFrames.splice(0)');
        await js('window.orbitTestFrames = null');
        let largestJump = 0;
        for (let frame = 1; frame < frames.length; frame++) {
            for (let member = 0; member < 4; member++) {
                if (!frames[frame].offsets[member] || !frames[frame - 1].offsets[member]) continue;
                const [x, y] = frames[frame].offsets[member];
                const [lastX, lastY] = frames[frame - 1].offsets[member];
                largestJump = Math.max(largestJump, Math.hypot(x - lastX, y - lastY));
            }
        }
        console.log(`Orbit render: ${idleFps.toFixed(1)} frames/s at 1600×900, largest label offset step ${largestJump.toFixed(1)}px`);
        assert.ok(largestJump < 37, 'nameplates do not snap between placements during a smooth sweep');

        await cdp('Emulation.setEmulatedMedia', { features:[{ name:'prefers-reduced-motion', value:'reduce' }] });
        await reloadView();
        const resting = await labels();
        await delay(200);
        assert.deepEqual(await labels(), resting, 'reduced motion pauses the automatic orbit');
        const nearMember = () => js("(() => { const r = document.querySelector('[data-member=\"1\"]').getBoundingClientRect(); return {x:r.x,y:r.y}; })()");
        for (const [dx, dy] of [[38, 0], [-38, 0], [0, 32], [0, -32]]) {
            const start = await nearMember();
            await drag(690 + dx, 440 + dy);
            const after = await waitFor(async () => {
                const current = await nearMember();
                return (dx ? current.x !== start.x : current.y !== start.y) && current;
            }, 2600);
            const movement = dx ? after.x - start.x : after.y - start.y;
            assert.ok(movement * (dx || dy) > 0, 'foreground member follows pointer ' +
                '(' + dx + ', ' + dy + '), observed displacement ' + movement);
            await drag(690 - dx, 440 - dy);
        }
        console.log('PASS foreground member tracks mouse right, left, down and up');
        const normalScale = await cameraScale();
        await drag(860, 300);
        assertScale(normalScale, await cameraScale(), 'diagonal drag');
        await drag(580, 545);
        assertScale(normalScale, await cameraScale(), 'reverse drag');
        const [wheelX, wheelY] = await canvasPoint();
        await cdp('Input.dispatchMouseEvent', { type:'mouseWheel', x:wheelX, y:wheelY, deltaX:0, deltaY:-140 });
        await delay(160);
        const zoomed = await cameraScale();
        assert.ok(zoomed > normalScale * 1.12, 'wheel zoom changes the framing');
        await drag(815, 390);
        assertScale(zoomed, await cameraScale(), 'drag after zoom');
        await cdp('Input.dispatchMouseEvent', { type:'mouseWheel', x:wheelX, y:wheelY, deltaX:0, deltaY:140 });
        await delay(160);
        assertScale(normalScale, await cameraScale(), 'wheel zoom out');
        console.log('PASS rotation preserves framing before and after explicit wheel zoom');
        for (const [endX, endY] of [[690, 178], [923, 440]]) {
            const initialCenters = await js('window.orbitTestCenters');
            await js('window.orbitTestPointerTrace = []');
            for (let i = 0; i < 3; i++) {
                const previousCenters = await js('window.orbitTestCenters');
                await drag(endX, endY);
                await waitFor(async () => JSON.stringify(await js('window.orbitTestCenters')) !== JSON.stringify(previousCenters), 2300)
                    .catch(async () => { throw new Error(`Long drag to (${endX}, ${endY}) did not move the camera: ${JSON.stringify(await js('window.orbitTestPointerTrace'))}`); });
            }
            const finalCenters = await js('window.orbitTestCenters');
            const maxError = Math.max(...finalCenters.map(([x, y], i) => Math.hypot(x - initialCenters[i][0], y - initialCenters[i][1])));
            assert.ok(maxError < 8, `camera does not return after a complete revolution: ${maxError.toFixed(1)}px; ${JSON.stringify(await js('window.orbitTestPointerTrace'))}`);
            await js('window.orbitTestPointerTrace = null');
            assertScale(normalScale, await cameraScale(), 'unbounded rotation');
        }
        console.log('PASS full horizontal and vertical camera rotation without a stop');
        await reloadView();
        assertScale(normalScale, await cameraScale(), 'reset');
        await shot('orbit-preview');
        console.log('PASS idle render, four members, and reduced motion');

        await cdp('Emulation.setEmulatedMedia', { features:[{ name:'prefers-reduced-motion', value:'no-preference' }] });
        await reloadView();
        const beforeFocus = await cameraScale();
        const planet = await js(`(() => {
            const canvas = document.getElementById('orbit').getBoundingClientRect();
            const [x, y] = window.orbitTestCenters[1];
            return { x: x + canvas.left, y: y + canvas.top, diameter: window.orbitTestDiameters[1] };
        })()`);
        await js('window.orbitTestFrames = []');
        await move('mousePressed',planet.x,planet.y,'left',1);
        await move('mouseReleased',planet.x,planet.y,'left',0);
        await waitFor(() => js(`(() => {
            const canvas = document.getElementById('orbit');
            const [x, y] = window.orbitTestCenters[1];
            return document.querySelector('#panelTitle strong').textContent === '大白龙' &&
                Math.abs(x - canvas.clientWidth / 2) < 2 && Math.abs(y - canvas.clientHeight * .44) < 2 &&
                window.orbitTestDiameters[1] > ${planet.diameter} * 1.15;
        })()`));
        const focusFrames = await js('window.orbitTestFrames.splice(0)');
        await js('window.orbitTestFrames = null');
        const scales = [beforeFocus, ...focusFrames.map(frame => frame.scale), await cameraScale()];
        const maxZoomStep = Math.max(...scales.slice(1).map((scale, i) => Math.abs(scale - scales[i]) / beforeFocus));
        assert.ok(Math.min(...scales) >= beforeFocus * .985 && maxZoomStep < .08,
            `the push-in remains continuous as the panel opens (largest scale step ${(maxZoomStep * 100).toFixed(1)}%)`);
        await shot('planet-focus-preview');
        const closeStart = await cameraScale();
        await js('window.orbitTestFrames = []');
        await click('closePanel');
        await waitFor(async () => Math.abs(await cameraScale() - beforeFocus) < beforeFocus * .002);
        const closing = await js('window.orbitTestFrames.splice(0)');
        await js('window.orbitTestFrames = null');
        const closingScales = [closeStart, ...closing.map(frame => frame.scale), await cameraScale()];
        assert.ok(Math.max(...closingScales) <= closeStart * 1.015 &&
            closingScales.slice(1).every((scale, i) => Math.abs(scale - closingScales[i]) < beforeFocus * .08),
            'closing the panel pulls back continuously without a scale jump');
        console.log(`PASS camera pushes in continuously as the panel opens, closing restores the view (largest scale step ${(maxZoomStep * 100).toFixed(1)}%)`);
        await click('runDemo');
        await waitFor(() => js("document.getElementById('messages')?.textContent.includes('出箱前压低机位')"));
        assert.equal(await js("document.getElementById('panel').hidden"), false);
        await shot('chat-preview');
        await waitFor(() => js("document.getElementById('status').textContent === '模拟任务已完成'"));
        assert.equal(await js("document.querySelectorAll('.message strong').length"),5);
        await click('openTasks');
        assert.equal(await js("document.querySelector('#taskList .task-row b').textContent"), '模拟已完成');
        await click('orbitMode');
        await js("document.querySelector('[data-member=\"1\"]').click()");
        assert.equal(await js("document.querySelector('#panelTitle strong').textContent"),'大白龙');
        await js("document.getElementById('message').value='检查摄影机视角'; document.getElementById('composer').requestSubmit()");
        await waitFor(() => js("document.getElementById('messages').textContent.includes('演示执行与回执')"));
        await click('focus');
        assert.equal(await js("document.getElementById('workspace').classList.contains('focused')"),true);
        await click('focus');
        await click('closePanel');
        assert.equal(await js("document.getElementById('panel').hidden"),true);
        console.log('PASS group handoffs, receipts, task record, direct member conversation, focus, panel close');

        await click('mention');
        await js("document.querySelectorAll('#agentsMenu button')[3].click()");
        assert.equal(await js("document.querySelector('#panelTitle strong').textContent"),'大肥鱼');
        await click('closePanel');
        await cdp('Emulation.setDeviceMetricsOverride', { width:430,height:820,deviceScaleFactor:1,mobile:false });
        await delay(200);
        assert.equal(await js("document.documentElement.scrollWidth"), 430);
        await click('openChat');
        await delay(200);
        assert.equal(await js("document.getElementById('composer').getBoundingClientRect().right <= innerWidth"), true);
        await shot('compact-preview');
        assert.equal(errors.length, 0, errors.join('\n'));
        assert.deepEqual(network.filter(url => /^https?:/.test(url)), []);
        console.log('PASS recipient picker, 430px viewport, zero JS exceptions, zero HTTP(S) requests');
    } finally {
        socket?.close();
        chrome.kill();
    }
}
verify().catch(error => { console.error(error); process.exitCode = 1; });





