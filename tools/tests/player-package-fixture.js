// A structural test package with one household metadata resource.
module.exports = function playerPackageFixture() {
  const bytes = Buffer.alloc(140);
  bytes.write('DBPF'); bytes.writeUInt32LE(2, 4);
  bytes.writeUInt32LE(1, 0x24); bytes.writeUInt32LE(36, 0x2c);
  bytes.writeUInt32LE(104, 0x40); bytes.writeUInt32LE(0xb4dd716b, 108);
  bytes.writeUInt32LE(1, 120); bytes.writeUInt32LE(96, 124);
  bytes.writeUInt32LE(8, 128); bytes.writeUInt32LE(8, 132);
  bytes.writeUInt32LE(0x0001ffff, 136);
  return bytes;
};
