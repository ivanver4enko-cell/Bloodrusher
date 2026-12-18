package ru.bloodrusher.auth;

import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.client.event.lifecycle.v1.ClientTickEvents;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayConnectionEvents;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayNetworking;
import net.fabricmc.fabric.api.networking.v1.PayloadTypeRegistry;
import net.minecraft.client.MinecraftClient;
import net.minecraft.network.RegistryByteBuf;
import net.minecraft.network.codec.PacketCodec;
import net.minecraft.network.codec.PacketCodecs;
import net.minecraft.network.packet.CustomPayload;
import net.minecraft.text.Text;
import net.minecraft.util.Identifier;

public final class BloodrusherAuthClient implements ClientModInitializer {
    private static final String PROPERTY = "bloodrusher.ticket";
    private static final Identifier CHANNEL = Identifier.of("bloodrusher", "auth");
    private static String ticket = "";
    private static int ticksWaiting;
    private static boolean joined;
    private static boolean sent;

    @Override
    public void onInitializeClient() {
        ticket = System.getProperty(PROPERTY, "");
        System.clearProperty(PROPERTY);
        PayloadTypeRegistry.playC2S().register(AuthPayload.ID, AuthPayload.CODEC);

        ClientPlayConnectionEvents.JOIN.register((handler, sender, client) -> {
            joined = true;
            sent = false;
            ticksWaiting = 0;
        });
        ClientPlayConnectionEvents.DISCONNECT.register((handler, client) -> {
            joined = false;
            sent = false;
            ticksWaiting = 0;
            ticket = "";
        });
        ClientTickEvents.END_CLIENT_TICK.register(this::onTick);
    }

    private void onTick(MinecraftClient client) {
        if (!joined || sent || ticket.isBlank() || client.player == null) return;
        var server = client.getCurrentServerEntry();
        if (server == null || !isBloodrusherServer(server.address)) return;

        ticksWaiting++;
        if (ticksWaiting > 100) {
            joined = false;
            client.player.sendMessage(Text.literal("[Bloodrusher] Сервер не принял канал авторизации."), false);
            return;
        }
        if (ClientPlayNetworking.canSend(AuthPayload.ID)) {
            ClientPlayNetworking.send(new AuthPayload("BR1:" + ticket));
            sent = true;
            joined = false;
            ticket = "";
        }
    }

    private boolean isBloodrusherServer(String address) {
        String normalized = address.toLowerCase();
        return normalized.equals("5.231.75.24:25707")
                || normalized.equals("bloodrusher.goida.host")
                || normalized.equals("bloodrusher.goida.host:25707");
    }

    private record AuthPayload(String value) implements CustomPayload {
        private static final CustomPayload.Id<AuthPayload> ID = new CustomPayload.Id<>(CHANNEL);
        private static final PacketCodec<RegistryByteBuf, AuthPayload> CODEC =
                PacketCodec.tuple(PacketCodecs.STRING, AuthPayload::value, AuthPayload::new);

        @Override
        public CustomPayload.Id<? extends CustomPayload> getId() { return ID; }
    }
}