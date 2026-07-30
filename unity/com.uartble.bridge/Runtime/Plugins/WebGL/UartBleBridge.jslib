// Browser WebSocket for the BLE UART bridge client.
//
// WebGL has no System.Net.WebSockets, so the managed transport calls into these
// and gets its frames back through four static callbacks. Handles are small
// integers rather than pointers so the managed side can keep a dictionary.

var UartBleBridgeLib = {
  $UartBleBridge: {
    sockets: {},
    nextHandle: 1,
    onOpen: null,
    onMessage: null,
    onClose: null,
    onError: null,

    // Hands a NUL-terminated copy of `text` to `fn`, then frees it.
    withCString: function (text, fn) {
      var size = lengthBytesUTF8(text) + 1;
      var ptr = _malloc(size);
      stringToUTF8(text, ptr, size);
      try {
        fn(ptr);
      } finally {
        _free(ptr);
      }
    },
  },

  UartBleBridge_SetCallbacks__deps: ['$UartBleBridge'],
  UartBleBridge_SetCallbacks: function (onOpen, onMessage, onClose, onError) {
    UartBleBridge.onOpen = onOpen;
    UartBleBridge.onMessage = onMessage;
    UartBleBridge.onClose = onClose;
    UartBleBridge.onError = onError;
  },

  UartBleBridge_Create__deps: ['$UartBleBridge'],
  UartBleBridge_Create: function (urlPtr) {
    var handle = UartBleBridge.nextHandle++;
    UartBleBridge.sockets[handle] = { url: UTF8ToString(urlPtr), ws: null };
    return handle;
  },

  UartBleBridge_Connect__deps: ['$UartBleBridge', 'malloc', 'free'],
  UartBleBridge_Connect: function (handle) {
    var entry = UartBleBridge.sockets[handle];
    if (!entry) return 0;

    var socket;
    try {
      socket = new WebSocket(entry.url);
    } catch (error) {
      UartBleBridge.withCString(String(error), function (ptr) {
        {{{ makeDynCall('vii', 'UartBleBridge.onError') }}}(handle, ptr);
      });
      return 0;
    }

    socket.binaryType = 'arraybuffer';
    entry.ws = socket;

    socket.onopen = function () {
      {{{ makeDynCall('vi', 'UartBleBridge.onOpen') }}}(handle);
    };

    socket.onmessage = function (event) {
      var bytes;
      var isText = 0;
      if (typeof event.data === 'string') {
        isText = 1;
        var size = lengthBytesUTF8(event.data) + 1;
        var scratch = _malloc(size);
        stringToUTF8(event.data, scratch, size);
        // Hand over the UTF-8 body without the terminator.
        {{{ makeDynCall('viiii', 'UartBleBridge.onMessage') }}}(handle, scratch, size - 1, isText);
        _free(scratch);
        return;
      }

      bytes = new Uint8Array(event.data);
      var ptr = _malloc(bytes.length || 1);
      HEAPU8.set(bytes, ptr);
      {{{ makeDynCall('viiii', 'UartBleBridge.onMessage') }}}(handle, ptr, bytes.length, isText);
      _free(ptr);
    };

    socket.onclose = function (event) {
      UartBleBridge.withCString(event.reason || '', function (ptr) {
        {{{ makeDynCall('viii', 'UartBleBridge.onClose') }}}(handle, event.code, ptr);
      });
    };

    socket.onerror = function () {
      // The browser deliberately withholds the reason; onclose follows.
      UartBleBridge.withCString('websocket error', function (ptr) {
        {{{ makeDynCall('vii', 'UartBleBridge.onError') }}}(handle, ptr);
      });
    };

    return 1;
  },

  UartBleBridge_Send__deps: ['$UartBleBridge'],
  UartBleBridge_Send: function (handle, dataPtr, offset, length, isText) {
    var entry = UartBleBridge.sockets[handle];
    if (!entry || !entry.ws || entry.ws.readyState !== 1) return 0;

    var start = dataPtr + offset;
    if (isText) {
      entry.ws.send(UTF8ToString(start, length));
    } else {
      // slice() copies: send() is asynchronous and the heap moves under us.
      entry.ws.send(HEAPU8.slice(start, start + length));
    }
    return 1;
  },

  UartBleBridge_Close__deps: ['$UartBleBridge'],
  UartBleBridge_Close: function (handle) {
    var entry = UartBleBridge.sockets[handle];
    if (!entry || !entry.ws) return;
    if (entry.ws.readyState === 0 || entry.ws.readyState === 1) {
      entry.ws.close(1000, 'client closing');
    }
  },

  UartBleBridge_Destroy__deps: ['$UartBleBridge'],
  UartBleBridge_Destroy: function (handle) {
    var entry = UartBleBridge.sockets[handle];
    if (!entry) return;
    if (entry.ws) {
      entry.ws.onopen = null;
      entry.ws.onmessage = null;
      entry.ws.onclose = null;
      entry.ws.onerror = null;
      if (entry.ws.readyState === 0 || entry.ws.readyState === 1) entry.ws.close();
    }
    delete UartBleBridge.sockets[handle];
  },
};

autoAddDeps(UartBleBridgeLib, '$UartBleBridge');
mergeInto(LibraryManager.library, UartBleBridgeLib);
