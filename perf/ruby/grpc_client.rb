# Copyright (c) ZeroC, Inc.
$LOAD_PATH.unshift("#{__dir__}/generated")
require 'grpc'
require_relative 'common'
require 'perf_services_pb'

o = options
credentials =
  if o[:tls] == 1
    GRPC::Core::ChannelCredentials.new(File.read("#{o[:certs]}/ca.pem"))
  else
    :this_channel_is_insecure
  end
stubs = Array.new(o[:connections]) do
  Perf::Echo::Stub.new(
    "#{o[:host]}:#{o[:port]}", credentials,
    channel_args: {
      'grpc.max_receive_message_length' => -1, # the default 4 MB is below the 10 MB payload
      'grpc.use_local_subchannel_pool' => 1 # one connection per channel
    }
  )
end
payload = Perf::Payload.new(data: "\x5a".b * o[:payload])
run_client(o) do |t|
  raise 'bad reply' if stubs[t % o[:connections]].echo(payload).data.bytesize != o[:payload]
end
