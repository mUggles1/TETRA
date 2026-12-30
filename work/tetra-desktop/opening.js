(() => {
    'use strict';

    const duration = 6.8;
    const motion = matchMedia('(prefers-reduced-motion: reduce)');
    const brand = document.querySelector('.brand');
    const fragment = document.getElementById('eclipseShader').textContent;
    const ease = (a, b, t) => {
        const x = Math.max(0, Math.min(1, (t - a) / (b - a)));
        return x * x * (3 - 2 * x);
    };
    const letters = [
        'M0 0H92V9H52V100H40V9H0Z',
        'M0 0H77V9H12V44H68V53H12V91H79V100H0Z',
        'M0 0H92V9H52V100H40V9H0Z',
        'M0 100V0H45Q84 0 84 29Q84 52 57 58L91 100H76L43 59H12V100ZM12 9V50H45Q72 50 72 29Q72 9 45 9Z',
        'M0 100L48 0H56L104 100H91L78 72H25L12 100ZM29 63H74L52 14Z'
    ].map(d => new Path2D(d));

    function createScene(canvas) {
        const gl = canvas.getContext('webgl2', {
            alpha: false, depth: false, antialias: false, powerPreference: 'high-performance'
        });
        if (!gl) return null;
        const program = gl.createProgram();
        function attach(type, source) {
            const shader = gl.createShader(type);
            gl.shaderSource(shader, source);
            gl.compileShader(shader);
            gl.attachShader(program, shader);
            gl.deleteShader(shader);
        }
        attach(gl.VERTEX_SHADER, `#version 300 es
            void main(){
                vec2 p=vec2((gl_VertexID<<1)&2,gl_VertexID&2);
                gl_Position=vec4(2.*p-1.,0.,1.);
            }`);
        attach(gl.FRAGMENT_SHADER, fragment);
        gl.linkProgram(program);
        if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
            for (const shader of gl.getAttachedShaders(program)) console.warn(gl.getShaderInfoLog(shader));
            gl.getExtension('WEBGL_lose_context')?.loseContext();
            return null;
        }
        gl.useProgram(program);
        const noise = new Uint8Array(512 * 512 * 4);
        let state = 3769;
        for (let i = 0; i < noise.length; i++) {
            state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
            noise[i] = state >>> 24;
        }
        gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 512, 512, 0, gl.RGBA, gl.UNSIGNED_BYTE, noise);
        gl.generateMipmap(gl.TEXTURE_2D);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
        const resolution = gl.getUniformLocation(program, 'resolution');
        const time = gl.getUniformLocation(program, 'time');
        return {
            draw(t) {
                gl.viewport(0, 0, canvas.width, canvas.height);
                gl.uniform2f(resolution, canvas.width, canvas.height);
                gl.uniform1f(time, t);
                gl.drawArrays(gl.TRIANGLES, 0, 3);
            },
            dispose() { gl.getExtension('WEBGL_lose_context')?.loseContext(); }
        };
    }

    function constellation(ctx, t, unit) {
        const phase = ease(2.06, 3.85, t);
        if (!phase) return;
        const colors = ['179,140,255', '222,235,255', '62,143,255', '255,150,77'];
        const angle = .06 + (1 - phase) * 1.4 + .08 * (t - 4);
        const pitch = .41 + .28 * (1 - phase);
        // One pole and a triangular base on the unit sphere.
        const release = ease(5.46, 6.62, t);
        const planets = release ? window.tetraOrbitControl?.projectedPlanets : null;
        const vertices = colors.map((_, i) => {
            const az = angle + (i - 1) * 2 * Math.PI / 3;
            const x = i ? Math.sqrt(8) / 3 * Math.sin(az) : 0;
            const y = i ? 1 / 3 : -1;
            const z = i ? Math.sqrt(8) / 3 * Math.cos(az) : 0;
            const depth = z * Math.cos(pitch) - y * Math.sin(pitch);
            const size = unit * (.082 + .38 * (1 - phase)) / (1 - depth * .11);
            const px = x * size, py = (y * Math.cos(pitch) + z * Math.sin(pitch)) * size;
            const target = planets?.find(p => p.index === i);
            if (!target) return [px, py, depth];
            const dx = (target.x / innerWidth - .5) * ctx.canvas.width - px;
            const dy = (target.y / innerHeight - .5) * ctx.canvas.height + .119 * unit - py;
            const arc = .22 * Math.sin(Math.PI * release);
            return [px + dx * release - dy * arc, py + dy * release + dx * arc, depth];
        });
        ctx.save();
        ctx.translate(0, -.119 * unit);
        ctx.globalCompositeOperation = 'lighter';
        vertices.forEach(([x, y, z], i) => {
            for (let j = i + 1; j < 4; j++) {
                const amount = ease(2.74 + .085 * (i + j), 3.79 + .06 * (i + j), t);
                if (!amount) continue;
                const [u, v] = vertices[j];
                const gradient = ctx.createLinearGradient(x, y, u, v);
                gradient.addColorStop(0, 'rgb(' + colors[i] + ')');
                gradient.addColorStop(1, 'rgb(' + colors[j] + ')');
                ctx.globalAlpha = (.59 + .14 * z) * (1 - release);
                ctx.strokeStyle = gradient;
                ctx.lineWidth = Math.max(.8, unit * .0011);
                ctx.beginPath();
                ctx.moveTo(x, y);
                ctx.lineTo(x + amount * (u - x), y + amount * (v - y));
                ctx.stroke();
            }
        });
        vertices.forEach(([x, y, z], i) => {
            ctx.globalAlpha = ease(2.06 + .08 * i, 2.74 + .08 * i, t);
            const r = unit * (.026 + .007 * z + .023 * (1 - phase) + .084 * release);
            const halo = ctx.createRadialGradient(x, y, 0, x, y, r);
            for (const [d, a] of [[0, 1], [.1, .86], [.26, .28], [.56, .06], [1, 0]]) {
                halo.addColorStop(d, 'rgba(' + colors[i] + ',' + a + ')');
            }
            ctx.fillStyle = halo;
            ctx.fillRect(x - r, y - r, 2 * r, 2 * r);
            ctx.fillStyle = '#fff';
            ctx.beginPath();
            ctx.arc(x, y, unit * (.0023 + z * .0004), 0, 2 * Math.PI);
            ctx.fill();
        });
        ctx.restore();
    }

    function wordmark(ctx, t, unit) {
        const reveal = ease(2.96, 4.76, t);
        if (!reveal) return;
        ctx.save();
        const scale = unit * (.00079 + .00004 * reveal + .000009 * (t - 4));
        ctx.translate(0, unit * .02);
        ctx.scale(scale, scale);
        const metal = ctx.createLinearGradient(0, 0, 2, 100);
        ['#ffffff','#e6f0ff','#9baecd','#d6e5ff','#fafcff'].forEach((c, i) => metal.addColorStop(i / 4, c));
        const spacing = 56 + 21 * reveal;
        const widths = [92, 79, 92, 91, 104];
        let x = -229 - 2 * spacing;
        const shine = -500 + ease(3.68, 5.77, t) * 1000;
        letters.forEach((path, i) => {
            ctx.save();
            ctx.translate(x, 0);
            ctx.globalAlpha = ease(2.94 + i * .11, 4.36 + i * .11, t) * (1 - ease(5.45, 6.19, t));
            ctx.shadowBlur = 9 * scale;
            ctx.shadowColor = '#020514';
            ctx.fillStyle = metal;
            ctx.fill(path, 'evenodd');
            ctx.shadowBlur = 0;
            ctx.strokeStyle = 'rgba(248,251,255,.92)';
            ctx.lineWidth = 1.05;
            ctx.stroke(path);
            const gleam = ctx.createLinearGradient(shine - x - 81, 0, shine - x + 77, 36);
            gleam.addColorStop(0, '#ffffff00');
            gleam.addColorStop(.5, '#ffffffef');
            gleam.addColorStop(1, '#ffffff00');
            ctx.fillStyle = gleam;
            ctx.shadowBlur = scale * 19;
            ctx.shadowColor = '#9acbff';
            ctx.fill(path, 'evenodd');
            ctx.restore();
            x += widths[i] + spacing;
        });
        ctx.restore();
    }

    function play() {
        if (document.querySelector('dialog[open]')) return;
        const stage = document.createElement('dialog');
        stage.id = 'tetraOpening';
        stage.setAttribute('aria-label', 'TETRA 开场动画，点击或按 Esc 跳过');
        const backdrop = document.createElement('canvas');
        const titles = document.createElement('canvas');
        stage.append(backdrop, titles);
        document.body.append(stage);
        const ctx = titles.getContext('2d');
        let scene, frame, started, previous, samples = 0, slow = 0, quality = 1;
        const listeners = new AbortController();
        const signal = listeners.signal;
        const dialogs = new MutationObserver(() => {
            if (document.querySelector('dialog[open]:not(#tetraOpening)')) finish();
        });
        dialogs.observe(document.body, {subtree: true, attributes: true, attributeFilter: ['open']});
        const timeout = setTimeout(finish, 9200);
        function finish() {
            if (signal.aborted) return;
            clearTimeout(timeout);
            cancelAnimationFrame(frame);
            listeners.abort();
            dialogs.disconnect();
            stage.close();
            stage.remove();
            scene?.dispose();
        }
        function render(now) {
            if (signal.aborted) return;
            try {
                started ??= now;
                const t = (now - started) / 1000;
                if (t >= duration) return finish();
                const w = innerWidth, h = innerHeight;
                const dpr = Math.min(devicePixelRatio, 2);
                const density = Math.min(dpr, Math.sqrt(2160000 / (w * h))) * quality;
                if (previous && ++samples <= 24 && now - previous > 32) slow++;
                if (samples === 24 && slow > 9) quality = .72;
                previous = now;
                if (backdrop.width !== Math.round(w * density) || backdrop.height !== Math.round(h * density)) {
                    backdrop.width = Math.round(w * density);
                    backdrop.height = Math.round(h * density);
                    titles.width = Math.round(w * dpr);
                    titles.height = Math.round(h * dpr);
                }
                scene?.draw(t);
                ctx.clearRect(0, 0, titles.width, titles.height);
                ctx.save();
                ctx.translate(titles.width / 2, titles.height / 2);
                const unit = Math.min(titles.height, titles.width * .88);
                constellation(ctx, t, unit);
                wordmark(ctx, t, unit);
                ctx.restore();
                stage.style.opacity = String(1 - ease(6.32, duration, t));
                backdrop.style.opacity = String(1 - ease(5.69, 6.50, t));
                stage.style.background = scene ? 'transparent' : '';
                frame = requestAnimationFrame(render);
            } catch (error) {
                console.warn('TETRA opening', error);
                finish();
            }
        }

        stage.addEventListener('click', finish, {signal});
        stage.addEventListener('cancel', finish, {signal});
        stage.addEventListener('close', finish, {signal});
        window.addEventListener('keydown', event => {
            if (event.key === 'Escape' || event.key === ' ' || event.key === 'Enter') {
                event.preventDefault();
                finish();
            }
            event.stopImmediatePropagation();
        }, {capture: true, signal});
        document.addEventListener('visibilitychange', () => { if (document.hidden) finish(); }, {signal});
        document.addEventListener('tetra-render-state', event => { if (event.detail.paused) finish(); }, {signal});
        motion.addEventListener('change', finish, {signal});
        backdrop.addEventListener('webglcontextlost', finish, {signal});
        try {
            stage.showModal();
            // Let the browser present the skip controls before compiling shaders.
            frame = requestAnimationFrame(() => {
                if (signal.aborted) return;
                try {
                    scene = createScene(backdrop);
                    if (!scene) {
                        backdrop.remove();
                        started = performance.now() - 2900;
                    }
                    frame = requestAnimationFrame(render);
                } catch (error) {
                    console.warn('TETRA opening', error);
                    finish();
                }
            });
        } catch (error) {
            console.warn('TETRA opening', error);
            finish();
        }
    }

    brand.title = '返回星盘 · Alt + 单击重播开场';
    brand.addEventListener('click', event => {
        if (!event.altKey) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        play();
    }, true);
    if (!motion.matches && performance.getEntriesByType('navigation')[0]?.type !== 'reload') play();
})();
