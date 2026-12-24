(() => {
  const active = new Map();
  const panel = $('#android-guard-panel');
  const stopAll = () => [...active.values()].forEach(stop => stop());
  window.addEventListener('pagehide', stopAll);
  document.addEventListener('visibilitychange', () => { if (document.hidden) stopAll(); });
  panel.addEventListener('toggle', () => { if (!panel.open) stopAll(); });
  $('#watch-zone').onclick = async () => {
    const zone = $('#android-zone');
    const key = zone.value;
    if (active.has(key)) return;
    const token = sessionStorage.getItem('homesentinel-auth');
    const send = body => post('/api/guard/watch/' + encodeURIComponent(key), body);
    const card = document.createElement('section');
    const title = document.createElement('strong');
    title.textContent = zone.selectedOptions[0].textContent;
    const status = document.createElement('p');
    const close = document.createElement('button');
    close.type = 'button';
    close.textContent = 'Đóng';
    const video = document.createElement('video');
    video.muted = video.autoplay = video.playsInline = true;
    video.style.width = '100%';
    card.append(title, status, video, close);
    $('#watch-streams').append(card);
    let pc, id, timer, stopped = false;
    const stop = error => {
      stopped = true;
      clearTimeout(timer);
      pc?.close();
      video.srcObject = null;
      if (active.get(key) === stop) active.delete(key);
      if (id) send({id,stop:true}).catch(() => {});
      id = null;
      if (error) status.textContent = error;
      else card.remove();
    };
    close.onclick = () => stop();
    active.set(key, stop);
    status.textContent = 'Đang kết nối · Hãy bật xem trực tiếp trên Android.';
    try {
      const {ice} = await send({});
      if (stopped) return;
      pc = new RTCPeerConnection({iceServers:ice});
      pc.addTransceiver('video', {direction:'recvonly'});
      pc.ontrack = e => { video.srcObject = new MediaStream([e.track]); };
      video.onplaying = () => { status.textContent = 'Trực tiếp'; };
      await pc.setLocalDescription(await pc.createOffer());
      const start = Date.now();
      while (!stopped && pc.iceGatheringState !== 'complete' && Date.now()-start < 6000)
        await new Promise(resolve => setTimeout(resolve,100));
      if (stopped) return;
      id = (await send({sdp:pc.localDescription.sdp})).id;
      if (stopped) return stop();
      const poll = async () => {
        if (stopped) return;
        if (token !== sessionStorage.getItem('homesentinel-auth') || currentRole !== 'owner') return stop();
        try {
          const answer = await send({id});
          if (stopped) return;
          if (answer.sdp && !pc.remoteDescription)
            await pc.setRemoteDescription({type:'answer',sdp:answer.sdp});
          if (pc.connectionState === 'failed' || (pc.connectionState !== 'connected' && Date.now()-start > 35000))
            return stop('Không nhận được video. Kiểm tra mạng, TURN và chế độ canh.');
          timer = setTimeout(poll, pc.remoteDescription ? 5000 : 1500);
        } catch (e) { if (!stopped) stop(e.message); }
      };
      poll();
    } catch (e) { if (!stopped) stop(e.message); }
  };
})();
