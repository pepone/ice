# Copyright (c) ZeroC, Inc.
require 'Ice'
require_relative 'common'
require_relative 'generated/Perf'

o = options
init_data = Ice::InitializationData.new
init_data.properties = Ice.createProperties
init_data.properties.setProperty('Ice.MessageSizeMax', '0') # the default 1 MB is below the 10 MB payload
init_data.properties.setProperty('IceSSL.CAs', "#{o[:certs]}/ca.pem") if o[:tls] == 1
Ice.initialize(init_data) do |communicator|
  endpoint = "echo:#{o[:tls] == 1 ? 'ssl' : 'tcp'} -h #{o[:host]} -p #{o[:port]}"
  proxies = Array.new(o[:connections]) { |i| Perf::EchoPrx.new(communicator, endpoint).ice_connectionId(i.to_s) }
  payload = "\x5a".b * o[:payload]
  run_client(o) do |t|
    raise 'bad reply' if proxies[t % o[:connections]].echo(payload).bytesize != o[:payload]
  end
end
